/** Shared by the desktop and the phone spec of the journal (AGT-5599): the mocked routes and two drawn pictures. */
import { expect, type Browser, type Page } from '@playwright/test';
import { JOURNAL_NOW, JOURNAL_SINCE, journalEntriesFixture, journalPageFixture } from '../../src/app/features/journal/testing/journal-fixtures';
import { expectNoHorizontalOverflow, json, type phoneCapture } from './mobile-phone';

export const DEPLOY = 'deploy:d-96';
export const CHECK = 'improvement:PROJ-001:DEMO-30';
export const DECISION = 'decision:card|DEMO-52|0';

/** What the routes answer; a test changes the field it is about. */
export interface JournalBackend {
  since: string | null;
  empty: boolean;
  /** The parameters of every read of the list. */
  readonly reads: string[];
}

/** Draws a small board as the before and after picture of a card. */
export async function drawPictures(browser: Browser): Promise<Record<'before' | 'after', Buffer>> {
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
  const draw = async (state: string) => {
    const card = (title: string, line: string) => `<div class="card"><b>${title}</b><span>${line}</span></div>`;
    await page.setContent(`<style>
      body { margin: 0; padding: 48px; display: grid; grid-template-columns: repeat(3, 1fr); gap: 32px; background: #eef1f4; font: 26px sans-serif; color: #1f2933; }
      h2 { font-size: 30px; margin: 0 0 24px; } .lane { background: #dfe4e9; border-radius: 12px; padding: 28px; height: 750px; }
      .card { background: #fff; border-radius: 10px; padding: 26px; margin-bottom: 22px; display: grid; gap: 12px; } span { color: #52606d; }
    </style>
    <div class="lane"><h2>In work</h2>${card('Import of orders', 'Runs on host A')}${card('Dates in the list', 'Runs on host B')}</div>
    <div class="lane"><h2>Waiting</h2>${card('Start page', state)}${card('Search field', 'Waiting')}</div>
    <div class="lane"><h2>Finished</h2>${card('Colours of the menu', 'Today, 08:10')}</div>`);
    return page.screenshot();
  };
  const pictures = { before: await draw('Waiting'), after: await draw('Waits for host B') };
  await page.close();
  return pictures;
}

export async function mockJournal(page: Page, pictures: Record<'before' | 'after', Buffer>, change: Partial<JournalBackend> = {}): Promise<JournalBackend> {
  const backend: JournalBackend = { since: JOURNAL_SINCE, empty: false, reads: [], ...change };
  await page.clock.setFixedTime(new Date(JOURNAL_NOW));
  await page.route('**/api/journal/visit', route => json(route, { since: backend.since }));
  await page.route(/\/api\/journal\/entry\?/, route => {
    const entry = journalEntriesFixture().find(item => item.id === new URL(route.request().url()).searchParams.get('id'));
    return entry ? json(route, entry) : route.fulfill({ status: 404, json: { error: 'journal-entry-not-found' } });
  });
  await page.route(/\/api\/journal(\?|$)/, route => {
    const { searchParams } = new URL(route.request().url());
    backend.reads.push(searchParams.toString());
    const kind = searchParams.get('kind');
    return json(route, journalPageFixture(backend.empty ? [] : journalEntriesFixture().filter(entry => kind === null || entry.kind === kind)));
  });
  await page.route('**/api/tasks/*/screenshot?**', route => route.fulfill({
    status: 200, contentType: 'image/png', body: route.request().url().includes('before') ? pictures.before : pictures.after,
  }));
  return backend;
}

/** The kind filter and the step counts share a surface in both layouts. */
export async function captureJournalFilters(page: Page, theme: 'light' | 'dark', capture: ReturnType<typeof phoneCapture>): Promise<void> {
  const width = page.viewportSize()!.width;
  const steps = page.getByTestId('journal-steps');
  const controls = page.locator('.journal__controls, .m-card').filter({ has: steps });
  await expect(controls).toHaveCSS('border-top-style', 'solid');
  await expect(controls.getByTestId('journal-filter-all')).toBeVisible();
  const list = page.locator('.journal__list, .m-list').filter({ has: page.getByTestId('journal-row') }).first();
  await expect(list).toHaveCSS('border-top-style', 'solid');
  await expect(steps.getByRole('listitem')).toHaveCount(6);
  for (const step of await steps.getByRole('listitem').all()) await expect(step).toHaveCSS('border-top-width', '0px');
  for (const [kind, count] of [['changed', 4], ['waits', 1], ['all', 7]] as const) {
    await page.getByTestId(`journal-filter-${kind}`).click();
    await expect(page.getByTestId('journal-row')).toHaveCount(count);
    await expectNoHorizontalOverflow(page, kind);
    await capture(page, `${kind}-filter-${width}-${theme}`);
  }
}
