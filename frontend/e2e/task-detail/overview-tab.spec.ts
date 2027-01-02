import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Locator, type Page } from '@playwright/test';
import { cardFigures, emptyCardFigures } from '../../src/app/features/task-detail/components/card-figures/testing/card-figures-fixtures';
import { unreviewedCardTeam } from '../../src/app/features/task-detail/components/card-team/testing/card-team-fixtures';
import { TASK_ID, TASK_REF } from '../helpers/delivery-tab-fixture';
import { mockOverviewTab, mockWatchdogEvidence, NEXT_TITLE, WATCHDOG_STOP, type OverviewFixture } from '../helpers/overview-tab-fixture';
import { dismissDevErrorDialog, setSettledTheme } from '../helpers/theme';

/** AGT-5867: Overview says what happens now and who has to act, and links six figures. Fully mocked. */
test.use({ timezoneId: 'UTC', reducedMotion: 'reduce' });
const evidence = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'overview');

async function open(page: Page, fixture: OverviewFixture = {}, width = 1440): Promise<string[]> {
  await page.clock.setFixedTime(new Date('2026-12-28T12:30:00Z'));
  const requests = await mockOverviewTab(page, fixture);
  await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
  await page.goto(`/#/tasks/${TASK_REF}/overview`, { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await expect(page.getByTestId('card-now')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('card-figure-delivery')).not.toContainText('Loading');
  return requests;
}

async function capture(page: Page, name: string): Promise<void> {
  mkdirSync(evidence, { recursive: true });
  await page.waitForLoadState('networkidle');
  await page.screenshot({ path: join(evidence, `${name}.png`), animations: 'disabled' });
}

const headline = (page: Page) => page.getByTestId('card-now-headline');
const steps = (page: Page) => page.getByTestId('card-way').getByRole('listitem');

for (const [width, theme] of [[1440, 'light'], [390, 'light'], [1440, 'dark'], [390, 'dark']] as const) {
  test(`shows the decision, the way and six figures at ${width} px in ${theme}`, async ({ page }) => {
    await open(page, {}, width);
    await setSettledTheme(page, theme);
    await expect(headline(page)).toHaveText('You decide: accept or send back');
    await expect(page.getByTestId('task-state')).toHaveAccessibleName(/You decide: accept or send back/);
    await expect(page.getByTestId('card-now-since')).toHaveText('Since 28 Dec, 11:58, 32m');
    await expect(steps(page)).toHaveText([/Brief, done/, /Build, done/, /Review, done/, /Merge, done.*28 Dec, 11:58/, /Accept, now.*You/, /Live, not yet.*With the next deploy/]);
    await expect(page.getByTestId('card-figures').getByRole('link')).toHaveText([/Code.*85 files/, /Tests.*30 new tests/, /Test coverage.*82 %/,
      /Delivery.*On develop/, /Cost.*\$11\.82/, /Time.*15h 18m/]);

    const [now, first, second, third] = await Promise.all(['card-now', 'card-figure-code', 'card-figure-tests', 'card-figure-coverage']
      .map(async id => (await page.getByTestId(id).boundingBox())!));
    expect(first.y).toBeGreaterThan(now.y + now.height);
    expect(first.y).toBeCloseTo(second.y, 0);
    const last = width === 390 ? second : third;
    expect(Math.abs(first.x - now.x) + Math.abs(last.x + last.width - now.x - now.width)).toBeLessThan(2);
    if (width === 390) expect(third.y).toBeGreaterThan(first.y);
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBe(0);
    for (const id of ['detail-panes', 'card-now', 'card-figure-delivery'])
      expect(await page.getByTestId(id).evaluate(element => element.scrollWidth - element.clientWidth), id).toBeLessThanOrEqual(0);
    await capture(page, `human-review-after-${width}-${theme}`);
  });
}

test('asks for the figures once and for no diff and no log', async ({ page }) => {
  const requests = await open(page);
  await page.waitForLoadState('networkidle');
  for (const read of ['/figures', '/team']) expect(requests.filter(path => path.endsWith(read)), read).toHaveLength(1);
  expect(requests.filter(path => /diff|output|log|\/tests$|details\/delivery/.test(path))).toEqual([]);
});

test('accepts the card with the action of the head', async ({ page }) => {
  await open(page);
  let moved: unknown = null;
  await page.route(new RegExp(`/tasks/${TASK_ID}/(?:state|move)(?:\\?|$)`), route => {
    moved = route.request().postDataJSON();
    return route.fulfill({ status: 200, contentType: 'application/json', body: '{}' });
  });
  await page.getByTestId('human-review-accept').click();
  await expect.poll(() => moved).toMatchObject({ targetState: '6-completed' });
});

test('sends the card back with a text, and keeps the text when the server refuses', async ({ page }) => {
  let refuse = true;
  const notes: unknown[] = [];
  const message = 'The gate isolates this card. Wait until it is done.';
  await open(page, { decision: request => {
    notes.push(request.postDataJSON());
    return refuse ? { status: 409, body: { error: 'batch-isolation', message } } : { status: 200, body: { decision: 'send-back', state: '2-ready' } };
  } });
  await page.getByTestId('human-review-send-back-open').click();
  const field = page.getByLabel('What should change?');
  await field.fill('Use the quiet tone.');
  await page.getByRole('button', { name: 'Send back to the agent' }).click();
  await expect(page.getByTestId('human-review-error')).toHaveText(message);
  await expect(field).toHaveValue('Use the quiet tone.');
  refuse = false;
  await page.getByRole('button', { name: 'Send back to the agent' }).click();
  await expect(page.getByTestId('human-review-send-back-form')).toHaveCount(0);
  expect(notes).toEqual([{ note: 'Use the quiet tone.' }, { note: 'Use the quiet tone.' }]);
});

for (const nextOffBoard of [false, true]) {
  test(`a draft stays with its card when the person moves to the next one${nextOffBoard ? ' and the page keeps its panel' : ''}`, async ({ page }) => {
    await open(page, { next: true, nextOffBoard });
    await page.getByTestId('human-review-send-back-open').click();
    await page.getByLabel('What should change?').fill('Only for the first card.');
    await page.getByTestId('studio-task-next').click();
    await expect(page.getByTestId('studio-view-title')).toContainText(NEXT_TITLE);
    await expect(headline(page)).toHaveText('You decide: accept or send back');
    await expect(page.getByTestId('human-review-send-back-form')).toHaveCount(0);
    await page.getByTestId('human-review-send-back-open').click();
    await expect(page.getByLabel('What should change?')).toHaveValue('');
    await expect(page.getByTestId('human-review-send-back')).toBeDisabled();
  });
}

for (const refused of [false, true]) {
  test(`a decision ${refused ? 'refused' : 'taken'} after the person moved on leaves the next card alone`, async ({ page }) => {
    let answer = () => { /* set by the route */ };
    await open(page, { next: true, nextOffBoard: true });
    await page.route(`**/api/tasks/${TASK_ID}/human-review/send-back**`, async route => {
      await new Promise<void>(resolve => { answer = resolve; });
      await route.fulfill({ status: refused ? 409 : 200, contentType: 'application/json',
        body: JSON.stringify(refused ? { error: 'batch-isolation', message: 'The gate isolates this card.' } : { decision: 'send-back', state: '2-ready' }) });
    });
    await page.getByTestId('human-review-send-back-open').click();
    await page.getByLabel('What should change?').fill('Only for the first card.');
    await page.getByTestId('human-review-send-back').click();
    await page.getByTestId('studio-task-next').click();
    await expect(page.getByTestId('studio-view-title')).toContainText(NEXT_TITLE);
    await expect(page.getByTestId('human-review-accept')).toBeEnabled();
    await page.getByTestId('human-review-send-back-open').click();
    await page.getByLabel('What should change?').fill('For the second card.');
    answer();
    await expect(page.getByText(refused ? 'The gate isolates this card.' : 'Sent back. The card moved to Ready')).toBeVisible();
    await expect(page.getByLabel('What should change?')).toHaveValue('For the second card.');
    await expect(page.getByTestId('human-review-error')).toHaveCount(0);
  });
}

test('holds Accept and shows why while the gate is red', async ({ page }) => {
  await open(page, { info: { integration: { status: 'pending', integrationBranch: 'develop', reason: 'The gate is red.' } },
    figures: cardFigures({ delivery: { ...cardFigures().delivery, state: 'delivered' } }) });
  await expect(page.getByTestId('human-review-accept')).toBeDisabled();
  await expect(page.getByTestId('card-now-held')).not.toBeEmpty();
  await expect(page.getByTestId('card-way-merge')).toHaveAttribute('aria-current', 'step');
});

for (const id of ['code', 'tests', 'coverage', 'delivery', 'cost', 'time'] as const) {
  test(`the tile ${id} opens its tab`, async ({ page }) => {
    await open(page);
    const pane = { code: 'code', tests: 'tests', coverage: 'tests', delivery: 'delivery', cost: 'cost', time: 'activity' }[id];
    await page.getByTestId(`card-figure-${id}`).click();
    await expect(page).toHaveURL(new RegExp(`/tasks/${TASK_REF}/${pane}`));
    await expect(page.getByTestId(`task-pane-tab-${pane}`)).toHaveAttribute('aria-selected', 'true');
  });
}

test('a card before its first run says what it waits for and why it has no figures', async ({ page }) => {
  await open(page, { info: { state: '2-ready', commit: null, commits: [], integration: null }, team: unreviewedCardTeam(),
    figures: { ...emptyCardFigures(), time: { seconds: 1920, open: true, totals: [{ phase: 'waiting', seconds: 1920 }] } } });
  await expect(headline(page)).toHaveText('Waits for a free place');
  await expect(page.getByTestId('card-now-run')).toBeEnabled();
  await expect(page.getByTestId('card-way-build')).toHaveAttribute('aria-current', 'step');
  await expect(page.getByTestId('card-figure-delivery')).toContainText('Nothing delivered yet');
});

test('a running card can be stopped', async ({ page }) => {
  await open(page, { info: { state: '3-progress', execution: { status: 'running', startedAt: '2026-12-28T12:10:00Z', cliType: 'claude', model: 'claude-opus-5-6' } } });
  await expect(headline(page)).toHaveText('The agent works');
  await expect(page.getByTestId('card-now-stop')).toBeEnabled();
  await expect(page.getByTestId('card-way-build')).toContainText('Agent');
});

test('a document and a project without deploys have no step Live', async ({ page }) => {
  const delivery = { ...cardFigures().delivery, deploys: false };
  await open(page, { info: { state: '6-completed', mode: 'concept' }, figures: cardFigures({ delivery: { ...delivery, document: true } }) });
  await expect(headline(page)).toHaveText('Accepted');
  await expect(steps(page)).toHaveCount(5);
});

test('an escalated card shows its steps inside the panel', async ({ page }) => {
  await open(page, { info: { state: '5e-escalated', parkedBlocker: { lane: '5e-escalated', blockerType: 'agent-needs-input', conditionKind: 'manual',
    conditionDescription: 'The key is stored in the secret store.', reason: 'The key for the mail service is missing.', parkedAt: '2026-12-28T08:00:00Z',
    requiresDecisionCard: false, decision: null } } });
  await expect(headline(page)).toHaveText('Stopped: Agent needs input');
  await expect(page.getByTestId('card-now').getByTestId('escalation-summary')).toBeVisible();
});

for (const width of [1440, 1280, 390]) {
  test(`an escalated card shows its parts without an own frame at ${width} px`, async ({ page }) => {
    await openWatchdogStop(page, width);
    const panel = page.getByTestId('card-now');
    const parts = ['parked-blocker', 'parked-watchdog-receipt', 'escalation-summary', 'escalation-delivery', 'escalation-findings',
      'escalation-council-follow-up', 'structured-follow-up-item', 'code-review-council-reaction', 'escalation-grade-documents'];
    for (const id of parts) {
      const frame = await panel.getByTestId(id).first().evaluate(element => {
        const style = getComputedStyle(element);
        return { border: style.borderTopWidth, background: style.backgroundColor, padding: style.paddingLeft };
      });
      expect(frame, id).toEqual({ border: '0px', background: 'rgba(0, 0, 0, 0)', padding: '0px' });
    }
    // The arrows of the notice rows stand on one line at the left edge, and every status has its word.
    const arrows = await panel.evaluate(element => [...element.querySelectorAll(
      '[data-testid="parked-blocker-toggle"], [data-testid="parked-session-toggle"], [data-testid="escalation-toggle"], [data-testid="escalation-details"] > details > summary')]
      .map(row => row.querySelector('app-disclosure-marker')!.getBoundingClientRect().x));
    expect(arrows).toHaveLength(6);
    expect(Math.max(...arrows) - Math.min(...arrows)).toBeLessThan(1);
    expect(await panel.locator('.status-indicator__label').evaluateAll(labels => labels.filter(label => !label.textContent?.trim()).length)).toBe(0);
    await expect(page.getByTestId('parked-blocker-recall')).toHaveCount(0);
    // The recovery row has room for its text, and its status is not cut.
    const title = page.getByTestId('escalation-title').locator('.status-indicator__label');
    expect(await title.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(0);
    expect((await page.getByTestId('escalation-toggle').boundingBox())!.width).toBeGreaterThan(280);
    expect(await panel.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(0);
    if (width === 1280) return;
    for (const theme of ['light', 'dark'] as const) {
      await setSettledTheme(page, theme);
      await capture(page, `escalated-after-${width}-${theme}`);
    }
  });
}

for (const width of [1440, 390]) {
  test(`the follow-up of an escalated card ends on a whole line and opens in place at ${width} px`, async ({ page }) => {
    await openWatchdogStop(page, width);
    const text = page.getByTestId('first-lines-window');
    const more = page.getByTestId('first-lines-more');
    await expect(more).toHaveText('Show all');
    expect(await cutLines(text)).toEqual({ cut: 0, below: true });
    await more.click();
    await expect(more).toHaveText('Show the first 12 lines');
    await expect.poll(() => cutLines(text)).toEqual({ cut: 0, below: false });
    // No part around the text scrolls by itself, up to the area that scrolls the whole tab.
    expect(await text.evaluate(element => {
      const panel = element.closest('[data-testid="card-now"]')!;
      for (let box: Element | null = element; box && box !== panel; box = box.parentElement)
        if (/auto|scroll/.test(getComputedStyle(box).overflowY)) return box.className;
      return null;
    })).toBeNull();
    await more.click();
    await expect.poll(() => cutLines(text)).toEqual({ cut: 0, below: true });
    // A control below the cut that gets the keyboard focus is seen.
    await text.locator('summary').last().focus();
    await expect(more).toHaveAttribute('aria-expanded', 'true');
  });
}

/** How many lines of text the lower edge of the element cuts, and whether text stands below that edge. */
function cutLines(text: Locator): Promise<{ cut: number; below: boolean }> {
  return text.evaluate(element => {
    const edge = element.getBoundingClientRect().bottom;
    const walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT);
    const range = document.createRange();
    let cut = 0;
    let below = false;
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      if (!node.textContent?.trim() || !node.parentElement?.checkVisibility()) continue;
      range.selectNodeContents(node);
      for (const box of range.getClientRects()) {
        if (box.top < edge - 1 && box.bottom > edge + 1) cut++;
        below ||= box.top >= edge - 1;
      }
    }
    return { cut, below };
  });
}

/** Opens the card the watchdog stopped, with the follow-up document unfolded. The Code tab reads the commits that Delivery counts. */
async function openWatchdogStop(page: Page, width: number): Promise<void> {
  await page.clock.setFixedTime(new Date('2026-12-28T12:30:00Z'));
  await mockOverviewTab(page, { info: WATCHDOG_STOP });
  await mockWatchdogEvidence(page);
  await page.setViewportSize({ width, height: 1700 });
  await page.goto(`/#/tasks/${TASK_REF}/code`, { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await page.getByTestId('task-pane-tab-overview').click({ timeout: 30_000 });
  await expect(page.getByTestId('escalation-delivery')).toBeVisible();
  await page.getByTestId('escalation-council-follow-up').locator('summary').first().click();
  await expect(page.getByTestId('structured-follow-up-item')).toHaveCount(2);
  await expect(page.getByTestId('parked-watchdog-receipt')).toBeVisible();
}
