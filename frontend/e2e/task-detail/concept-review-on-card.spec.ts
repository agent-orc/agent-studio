import { expect, test, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { createServer, type Server } from 'node:http';
import { mkdirSync, readFileSync, writeFileSync, existsSync, statSync } from 'node:fs';
import { extname, join, normalize, resolve } from 'node:path';
import { api } from '../helpers/api';
import { createJob, getJob, moveJob } from '../helpers/jobs';
import { setTheme, type Theme } from '../helpers/theme';

// AGT-5018 (owner decisions E3, E4): a finished concept card is reviewed on the card.
// It waits in Human review under Concept review on the decision desk, its workbench
// decisions are decided as blocks, paragraph comments become one follow-up round,
// and approval creates its implementation cards once and accepts the card. The spec
// runs on the isolated demo stack with a real backend; no route is mocked.
const PROJECT = 'Demo App';
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5018'));
const DESIGN = resolve(__dirname, '..', '..', '..', 'docs', 'design');
const VIEWPORTS = [{ width: 1440, height: 900 }, { width: 390, height: 844 }] as const;
const THEMES: Theme[] = ['light', 'dark'];

interface WatchPath { name: string; path: string; rootPath: string }
interface Planted { jobId: string; key: string; watchPath: string; slug: string; title: string }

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

async function openCard(page: Page, concept: Planted, theme: Theme): Promise<void> {
  await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
  await page.emulateMedia({ colorScheme: theme });
  await page.goto(`/#/tasks/${encodeURIComponent(concept.key)}`);
  await setTheme(page, theme);
  const dismiss = page.getByTestId('crash-recovery-dismiss').first();
  if (await dismiss.isVisible().catch(() => false)) await dismiss.click({ force: true });
  const conceptTab = page.getByTestId('prompt-tab-concept');
  await expect(conceptTab).toBeVisible({ timeout: 30_000 });
  if (await conceptTab.getAttribute('aria-selected') !== 'true') await conceptTab.click();
}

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
    await expect(row).toContainText('Concept review');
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

/** A delivered concept card in Human review with its own placed, reviewed Dossier. */
async function plantConcept(label: string): Promise<Planted> {
  const watchPaths = await api<WatchPath[]>('/api/watch-paths');
  const wp = watchPaths.find(candidate => candidate.name === PROJECT) ?? watchPaths[0];
  const suffix = `${Date.now().toString(36)}${Math.floor(Math.random() * 1296).toString(36)}`;
  const title = `Concept review ${label} ${suffix}`;
  const created = await createJob({
    id: `e2e-concept-review-${label}-${suffix}`, title, watchPath: wp.path, targetState: '2-ready',
    mode: 'concept', requiresIntegration: false, fixture: false,
  });
  await expect.poll(async () => (await readCard(created.id, wp.path).catch(() => null))?.key ?? null,
    { timeout: 30_000 }).not.toBeNull();
  const key = (await readCard(created.id, wp.path)).key!;
  const slug = `concept-review-${label}-${suffix}`;
  writeDossier(resolve(process.env['PW_E2E_WORKSPACE']!, 'projects', 'demo-app'), slug, key);

  await moveJob(created.id, wp.path, '5-human-review');
  const folder = (await getJob(created.id, wp.path)).folderPath;
  mkdirSync(join(folder, '.metadata'), { recursive: true });
  writeFileSync(join(folder, '.metadata', 'concept-workbench.json'), JSON.stringify({
    repoRelativeDirectory: `docs/${slug}`, repoRelativeEntrypoint: `docs/${slug}/index.html`,
    title: 'Export retention concept', publishedAt: new Date().toISOString(),
  }));
  writeFileSync(join(folder, 'steer-pending.json'), JSON.stringify({
    waitStartedAt: new Date().toISOString(), kind: 'concept-sight-review',
    question: 'Review the concept Dossier, then promote its implementation cards or finish with no implementation.',
  }));
  await api(`/api/tasks/${encodeURIComponent(created.id)}/concept-dossier?watchPath=${encodeURIComponent(wp.path)}`, {
    method: 'POST', body: JSON.stringify({ path: `docs/${slug}/index.html`, noDossierNeeded: false }),
  });
  await seedPassingConceptReview(created.id, wp.path);
  await expect.poll(async () => (await readCard(created.id, wp.path)).conceptReview ?? null,
    { timeout: 30_000 }).not.toBeNull();
  return { jobId: created.id, key, watchPath: wp.path, slug, title };
}

/** The card with the fields this spec reads beyond the shared Job shape. */
async function readCard(jobId: string, watchPath: string) {
  return await getJob(jobId, watchPath) as Awaited<ReturnType<typeof getJob>>
    & { key?: string | null; conceptReview?: { question: string | null } | null };
}

/** Acceptance needs a passing content verdict for the current brief, as the local review writes it. */
async function seedPassingConceptReview(jobId: string, watchPath: string): Promise<void> {
  const claim = await api<{ contentReview?: { currentBriefVersion?: string } }>(
    `/api/tasks/${encodeURIComponent(jobId)}/delivery-claim?watchPath=${encodeURIComponent(watchPath)}`);
  const briefVersion = claim.contentReview?.currentBriefVersion;
  if (!briefVersion) throw new Error('The delivery claim names no current brief version.');
  const folder = (await getJob(jobId, watchPath)).folderPath;
  writeFileSync(join(folder, 'content-review-context.json'), JSON.stringify({ briefVersion }));
  writeFileSync(join(folder, 'aspect-concept-fit.json'),
    JSON.stringify({ status: 'pass', summary: 'Fixture concept fit for the AGT-5018 concept review spec.' }));
}

function writeDossier(repository: string, slug: string, cardKey: string): void {
  const directory = join(repository, 'docs', slug);
  mkdirSync(directory, { recursive: true });
  writeFileSync(join(directory, 'workbench.json'), JSON.stringify({
    schemaVersion: 1, id: slug, title: 'Export retention concept',
    summary: 'Choose the retention window for rendered exports and whether a customer gets proof of deletion.',
    entrypoint: 'index.html', status: 'decision-pending', phase: 'decision-ready',
    updatedAt: new Date().toISOString(), sourceTaskKeys: [cardKey], relatedTaskKeys: [],
    openDecisions: [
      {
        id: 'CR-D1', decisionId: 'window', title: 'Retention window',
        question: 'Which retention window becomes the default for rendered exports?',
        options: { 'window-7': '7 days', 'window-30': '30 days' }, recommended: 'window-30',
        recommendation: '30 days covers a full monthly reporting cycle.',
        rationale: 'Most customers download their exports once a month.', status: 'open',
      },
      {
        id: 'CR-D2', decisionId: 'proof', title: 'Deletion proof',
        question: 'Does a customer get proof that an expired export was deleted?',
        options: { 'proof-receipt': 'A deletion receipt per export', 'proof-none': 'No proof' },
        recommended: 'proof-receipt', recommendation: 'Send a deletion receipt per export.',
        rationale: 'A receipt answers the privacy question without a support ticket.', status: 'open',
      },
    ],
    implementationTasks: [{
      id: 'retention-window', title: 'Store the export retention window',
      promptMarkdown: 'Store the chosen export retention window as the project default and delete rendered exports older than it. Add one test that an export older than the window is gone.',
    }],
  }, null, 2) + '\n');
  writeFileSync(join(directory, 'index.html'), `<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"><title>Export retention concept</title>
<style>body{font-family:system-ui,sans-serif;max-width:60rem;margin:2rem auto;line-height:1.5}</style></head>
<body>
<h1>Export retention concept</h1>
<section data-concept-section="alternatives"><h2>Alternatives</h2>
<p>A rendered export is a copy of customer data with a lifetime. Seven days keeps the copy surface small, thirty days covers a monthly reporting cycle.</p>
<p>Ninety days covers a quarter but is the hardest window to justify without a proof of deletion.</p></section>
<section data-concept-section="recommendation"><h2>Recommendation</h2>
<p>Keep rendered exports for thirty days and send a deletion receipt per export.</p>
<section data-decision-id="window" data-decision-kind="single" data-decision-label="Retention window">
<h3>Which retention window becomes the default for rendered exports?</h3>
<label data-option-id="window-7"><input type="radio" name="window"> 7 days</label>
<label data-option-id="window-30"><input type="radio" name="window" checked> 30 days</label></section>
<section data-decision-id="proof" data-decision-kind="single" data-decision-label="Deletion proof">
<h3>Does a customer get proof that an expired export was deleted?</h3>
<label data-option-id="proof-receipt"><input type="radio" name="proof" checked> A deletion receipt per export</label>
<label data-option-id="proof-none"><input type="radio" name="proof"> No proof</label></section></section>
<section data-concept-section="evidence"><h2>Evidence</h2>
<p>Support answered fourteen deletion questions last quarter; each one needed a manual storage check.</p></section>
<section data-concept-section="open-decisions"><h2>Open decisions</h2>
<p>The retention window and the deletion proof are open for the owner.</p></section>
</body></html>
`);
  execFileSync('git', ['-C', repository, 'add', '--', `docs/${slug}`], { encoding: 'utf8' });
  execFileSync('git', ['-C', repository, '-c', 'user.name=Concept Review Fixture', '-c', 'user.email=fixture@demo.invalid',
    'commit', '-q', '-m', `test: concept review fixture ${slug}`], { encoding: 'utf8' });
}

async function readWorkbench(slug: string): Promise<{ workbench: { recordedResponses?: { decisionId: string; selectedOptionIds: string[] }[] } }> {
  return api(`/api/projects/${encodeURIComponent(PROJECT)}/workbenches/${encodeURIComponent(slug)}`);
}

async function boardTitles(): Promise<string[]> {
  const board = await api<Record<string, { title?: string | null }[] | unknown>>('/api/v1/studio/board');
  return Object.values(board).filter((lane): lane is { title?: string | null }[] => Array.isArray(lane))
    .flat().map(card => card.title ?? '');
}

/**
 * Serves docs/design so the matching prototype view renders beside each capture.
 * Increment 2 loads its base files from `../prototype/`, which the design branch
 * does not carry; Increment 3 ships the same base files, so they are served from there.
 */
async function servePrototypes(): Promise<{ server: Server; url: string }> {
  const types: Record<string, string> = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml' };
  const server = createServer((request, response) => {
    const path = decodeURIComponent((request.url ?? '/').split('?')[0]).replace(/^\/prototype\//, '/prototype-inc3/');
    const target = normalize(join(DESIGN, path));
    if (!target.startsWith(DESIGN) || !existsSync(target) || !statSync(target).isFile()) {
      response.writeHead(404).end();
      return;
    }
    response.writeHead(200, { 'content-type': types[extname(target)] ?? 'application/octet-stream' });
    response.end(readFileSync(target));
  });
  await new Promise<void>(done => server.listen(0, '127.0.0.1', () => done()));
  const address = server.address();
  const port = typeof address === 'object' && address ? address.port : 0;
  return { server, url: `http://127.0.0.1:${port}` };
}
