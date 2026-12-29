import { expect, test, type Page } from '@playwright/test';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { CARD, CARDS, DOSSIERS as DOSSIER_COUNT, DOSSIER_TITLE, installLargeStudio } from './page-load-api-budget.fixture';

/**
 * AGT-5641: a page asks at the start only for data that it shows. Every limit
 * is fixed: a page that reads one of the four large answers again, or a second
 * time, fails here. The limits leave room for small reads of a page.
 */
const KB = 1_000;
const BOARD = '/api/v1/studio/board';
const SETTINGS = '/api/projects/settings';
const DOSSIERS = '/api/workbenches';
const INVENTORY = '/api/git/inventory';

interface Budget { address: string; shown: string; bytes: number; answers: number; board: 'brief' | 'cards' | 'whole' }
const PAGES: Budget[] = [
  { address: '#/overview', shown: 'studio-view-tab-chats', bytes: 850 * KB, answers: 70, board: 'cards' },
  { address: '#/workspace/team', shown: 'team-page', bytes: 250 * KB, answers: 70, board: 'brief' },
  { address: '#/decisions/needs', shown: 'decisions-area', bytes: 250 * KB, answers: 70, board: 'brief' },
  { address: `#/tasks/${CARD}`, shown: 'studio-task', bytes: 850 * KB, answers: 85, board: 'cards' },
  { address: '#/projects/website/settings', shown: 'project-settings-basics', bytes: 250 * KB, answers: 70, board: 'brief' },
  { address: '#/projects/website/settings/general', shown: 'project-settings-panel', bytes: 300 * KB, answers: 80, board: 'brief' },
  { address: '#/projects/website/settings/repository', shown: 'project-settings-panel', bytes: 250 * KB, answers: 80, board: 'brief' },
  { address: '#/projects/website/settings/execution', shown: 'project-settings-panel', bytes: 250 * KB, answers: 80, board: 'brief' },
  { address: '#/board', shown: 'lane-count-2-ready', bytes: 850 * KB, answers: 70, board: 'cards' },
  // A board of one project filters the cards, so its one read brings every card.
  { address: '#/projects/website/board', shown: 'lane-count-2-ready', bytes: 3_700 * KB, answers: 70, board: 'whole' },
];

interface Answer { path: string; query: URLSearchParams; bytes: number }

/** Opens an address and returns the API answers up to the moment the page asks for nothing more. */
async function load(page: Page, address: string, shown: string, smallAnswers = true): Promise<Answer[]> {
  const answers: Answer[] = [];
  let open = 0;
  let last = Date.now();
  const isApi = (url: string) => new URL(url).pathname.startsWith('/api/');
  page.on('request', request => { if (isApi(request.url())) { open++; last = Date.now(); } });
  page.on('requestfailed', request => { if (isApi(request.url())) open--; });
  page.on('requestfinished', async request => {
    if (!isApi(request.url())) return;
    const url = new URL(request.url());
    const body = await (await request.response())?.body().catch(() => null);
    answers.push({ path: url.pathname, query: url.searchParams, bytes: body?.length ?? 0 });
    open--;
    last = Date.now();
  });
  await installLargeStudio(page, smallAnswers);
  await page.goto(`/${address}`, { waitUntil: 'domcontentloaded' });
  await expect(page.getByTestId(shown).first()).toBeVisible({ timeout: 30_000 });
  await expect.poll(() => open === 0 && Date.now() - last > 1_500, { timeout: 30_000 }).toBe(true);
  await expect(page.getByTestId('error-dialog-message')).toHaveCount(0);
  return answers;
}

const of = (answers: Answer[], path: string) => answers.filter(answer => answer.path === path);
const total = (answers: Answer[]) => answers.reduce((sum, answer) => sum + answer.bytes, 0);

for (const { address, shown, bytes, answers: limit, board } of PAGES) {
  test(`${address} stays within its API budget on a board of ${CARDS} cards`, async ({ page }) => {
    const answers = await load(page, address, shown);
    if (process.env.JOB_RESULTS_DIR) {
      const folder = join(process.env.JOB_RESULTS_DIR, 'page-load-api');
      mkdirSync(folder, { recursive: true });
      writeFileSync(join(folder, `${address.replace(/\W+/g, '-').slice(1)}.json`), JSON.stringify({ address, answers: answers.length,
        bytes: total(answers), largest: [...answers].sort((a, b) => b.bytes - a.bytes).slice(0, 5)
          .map(answer => ({ request: `${answer.path}?${answer.query}`, bytes: answer.bytes })) }, null, 2));
    }

    expect(total(answers), 'bytes of all API answers').toBeLessThan(bytes);
    expect(answers.length, 'number of API answers').toBeLessThan(limit);
    const boards = of(answers, BOARD);
    expect(boards, 'the board is read once').toHaveLength(1);
    expect(boards[0].query.get('full') ? 'whole' : boards[0].query.get('view') ?? 'cards').toBe(board);
    expect(of(answers, SETTINGS).length, 'the project settings are read at most once').toBeLessThanOrEqual(1);
    if (address.includes('/settings')) expect(of(answers, SETTINGS)[0].query.get('project')).toBe('Website');
    expect(of(answers, DOSSIERS).map(answer => answer.query.get('view'))).toEqual(['index']);
    expect(of(answers, INVENTORY).map(answer => answer.query.get('view')))
      .toEqual(address.endsWith('/general') ? ['branches'] : []);
  });
}

test('the first page with cards reads them once after a page without cards', async ({ page }) => {
  const answers = await load(page, '#/workspace/team', 'team-page');
  await page.evaluate(() => { location.hash = '#/board'; });
  await expect(page.getByTestId('lane-scroll-2-ready').locator('app-job-card').first()).toContainText('Card 1');
  await expect.poll(() => of(answers, BOARD).map(answer => answer.query.get('view'))).toEqual(['brief', null]);
  await page.evaluate(() => { location.hash = '#/decisions/needs'; });
  await expect(page.getByTestId('decisions-area')).toBeVisible();
  await page.evaluate(() => { location.hash = '#/board'; });
  await expect(page.getByTestId('lane-count-2-ready')).toBeVisible();
  await page.waitForTimeout(500);
  expect(of(answers, BOARD)).toHaveLength(2);
});

test('sidebar numbers, footer, decisions and dossier names are the same as with the full answers', async ({ browser }) => {
  const read = async (smallAnswers: boolean) => {
    const page = await browser.newPage();
    const answers = await load(page, '#/decisions/needs', 'decisions-area', smallAnswers);
    const counts = await page.locator('[data-testid^="studio-nav-count-"]').evaluateAll(items =>
      items.map(item => `${item.getAttribute('data-testid')} ${item.textContent?.trim()}`));
    const shown = {
      counts, needsYou: await page.getByTestId('studio-attention-count').textContent(),
      footer: await page.getByTestId('studio-statusbar').innerText(), decisions: await page.getByTestId('decisions-area').innerText(),
    };
    await page.close();
    return { shown, bytes: total(answers) };
  };
  const [small, full] = await Promise.all([read(true), read(false)]);

  expect(small.shown).toEqual(full.shown);
  expect(small.shown.counts).toContain('studio-nav-count-decisions 50');
  expect(small.shown.counts).toContain(`studio-nav-count-documents ${DOSSIER_COUNT}`);
  expect(small.shown.decisions).toContain(DOSSIER_TITLE);
  // The comparison is real: the full answers are far above the budget of the page.
  expect(full.bytes).toBeGreaterThan(1_000 * KB);
});
