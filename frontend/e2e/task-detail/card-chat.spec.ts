import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { CARD, COMMITS, FILES, OTHER_CARD, PICTURE, WATCH_PATH, installCardChat } from '../helpers/card-chat-fixture';
import { openPane, type TaskPane } from '../helpers/task-panes';
import { setSettledTheme } from '../helpers/theme';

/** AGT-5860: the chat beside the card page knows the card, the tab and the selection. */
test.use({ reducedMotion: 'reduce' });

const WIDE = { width: 1440, height: 900 };
const PHONE = { width: 390, height: 844 };

async function openCard(page: Page, card = CARD): Promise<void> {
  await page.goto(`/?job=${card.id}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
  await cardReady(page);
}

async function cardReady(page: Page): Promise<void> {
  await expect(page.getByTestId('detail-panes')).toBeVisible({ timeout: 30_000 });
}

const sheet = (page: Page) => page.getByTestId('orch-side-sheet');
const chatButton = (page: Page) => page.getByTestId('task-chat');
const recipient = (page: Page) => page.getByTestId('card-chat-recipient-name');
const about = (page: Page) => page.getByTestId('card-chat-about');
const questions = (page: Page) => page.getByTestId('card-chat-question');

async function chooseRecipient(page: Page, id: string): Promise<void> {
  await recipient(page).click();
  // The list grows when the team arrives; until then its rows still move.
  await expect(page.locator('[data-testid^="card-chat-recipients-item-"]').nth(3)).toBeVisible();
  await page.getByTestId(`card-chat-recipients-item-${id}`).click();
}

async function send(page: Page, text: string): Promise<void> {
  await page.getByTestId('chat-input').fill(text);
  await page.getByRole('button', { name: 'Send', exact: true }).click();
}

const TABS: readonly [TaskPane, string, string, string[]][] = [
  ['overview', 'Riley, Review lead', 'About the whole card', ['What do I have to decide?', 'What is the risk if I accept?', 'What changes for me?']],
  ['brief', 'Casey, Chief of staff', 'About Brief', ['Say it in one sentence', 'Is everything from the brief built?', 'What is left out, and who does it?']],
  ['code', 'Quinn, Quality lead', 'About Code', ['Where should I look first?', 'Which parts does it touch?']],
  ['tests', 'Quinn, Quality lead', 'About Tests', ['What is not tested?', 'Did a test fail?', 'Which conditions have no proof?']],
  ['delivery', 'Remy, Release manager', 'About Delivery', ['When does it go live?']],
  ['pictures', 'Quinn, Quality lead', 'About Pictures', ['Which pictures has nobody judged?']],
  ['team', 'Riley, Review lead', 'About Team', ['What did the last round find?']],
  ['activity', 'Casey, Chief of staff', 'About Activity', ['What took the longest?', 'Why were there several attempts?']],
  ['cost', 'Cora, Cost controller', 'About Cost', ['Is that a lot?', 'What did the repairs cost?']],
  ['related', 'Casey, Chief of staff', 'About Related', ['What waits for this card?', 'Who changed the same files?']],
];

test('each tab names who answers, what it is about and its questions', async ({ page }) => {
  await installCardChat(page);
  await page.setViewportSize(WIDE);
  await openCard(page);
  await expect(sheet(page)).toBeVisible();
  await expect(page.getByTestId('orch-panel-card')).toHaveText(/Chat\s*FIX-20/);
  await expect(chatButton(page)).toHaveAttribute('aria-pressed', 'true');
  await expect.poll(async () => Math.round((await sheet(page).boundingBox())!.width)).toBe(336);
  await expect(page.getByTestId('chat-input')).toHaveAttribute('placeholder', 'Ask, or say what should change');

  for (const [pane, who, what, asks] of TABS) {
    await openPane(page, pane);
    await expect(recipient(page), pane).toHaveText(who);
    await expect(about(page), pane).toHaveText(what);
    await expect(questions(page), pane).toHaveText(asks);
  }
});

test('the chip follows the selection and can go back to the whole card', async ({ page }) => {
  const calls = await installCardChat(page);
  await page.setViewportSize(WIDE);
  await openCard(page);

  await openPane(page, 'code');
  await page.getByRole('treeitem', { name: /TeamRound\.cs/ }).click();
  await expect(about(page)).toHaveText('About TeamRound.cs');
  await expect(questions(page).first()).toHaveText('What does this file do here?');
  await questions(page).first().click();
  await expect.poll(() => calls.sent.length).toBe(1);
  expect(calls.sent[0]).toMatchObject({
    text: 'What does this file do here?', recipient: { instanceId: 'quinn' },
    contextEnvelope: { focus: { kind: 'file', tab: 'code', path: FILES[1] } },
  });
  expect(COMMITS).toContain((calls.sent[0] as { contextEnvelope: { focus: { commit?: string } } }).contextEnvelope.focus.commit ?? COMMITS[0]);
  await expect(questions(page)).toHaveText(['Where should I look first?', 'Which parts does it touch?']);

  await page.getByRole('button', { name: 'Ask about the whole card instead' }).click();
  await expect(about(page)).toHaveText('About the whole card');
  await send(page, 'And the whole card?');
  await expect.poll(() => calls.sent.length).toBe(2);
  expect(calls.sent[1]['contextEnvelope']).not.toHaveProperty('focus');

  await openPane(page, 'pictures');
  await page.getByTestId('picture-comment').click();
  await expect(about(page)).toHaveText(`About ${PICTURE.caption}, after, desktop, light`);
  expect(calls.runs).toEqual([]);
});

test('closing the chat holds on other tabs, other cards and after a reload', async ({ page }) => {
  await installCardChat(page);
  await page.setViewportSize(WIDE);
  await openCard(page);
  await page.getByRole('button', { name: 'Close the chat' }).click();
  await expect(sheet(page)).toBeHidden();
  await expect(chatButton(page)).toHaveAttribute('aria-pressed', 'false');

  await openPane(page, 'tests');
  await expect(sheet(page)).toBeHidden();
  await openCard(page, OTHER_CARD);
  await expect(sheet(page)).toBeHidden();
  await page.reload();
  await cardReady(page);
  await expect(sheet(page)).toBeHidden();

  await chatButton(page).click();
  await expect(sheet(page)).toBeVisible();
  await page.reload();
  await expect(sheet(page)).toBeVisible();
});

test('a chosen recipient stays for this card only', async ({ page }) => {
  await installCardChat(page);
  await page.setViewportSize(WIDE);
  await openCard(page);
  await chooseRecipient(page, 'cora');
  await openPane(page, 'tests');
  await expect(recipient(page)).toHaveText('Cora, Cost controller');
  await page.reload();
  await expect(recipient(page)).toHaveText('Cora, Cost controller');
  await openCard(page, OTHER_CARD);
  await expect(recipient(page)).not.toHaveText('Cora, Cost controller');
});

test('without the role of the tab Studio chooses who answers', async ({ page }) => {
  await installCardChat(page, { team: [] });
  await page.setViewportSize(WIDE);
  await openCard(page);
  await openPane(page, 'cost');
  await expect(recipient(page)).toContainText('Studio');
});

test('a question to a member leaves the card alone and a refusal is shown', async ({ page }) => {
  const calls = await installCardChat(page, { refuse: { status: 400, code: 'context-focus-tab-unknown', error: 'The card has no such tab.' } });
  await page.setViewportSize(WIDE);
  await openCard(page);
  await openPane(page, 'tests');
  await send(page, 'Please run the tests again');
  await expect(sheet(page)).toContainText('The card has no such tab.');
  expect(calls.sent).toHaveLength(1);
  expect(calls.runs).toEqual([]);
});

test('a message to the running Agent goes to its run', async ({ page }) => {
  const calls = await installCardChat(page, { running: true, state: '3-progress' });
  await page.setViewportSize(WIDE);
  await openCard(page);
  await chooseRecipient(page, 'card-agent');
  await expect(recipient(page)).toHaveText('Agent, Builds this card');
  await send(page, 'Keep the old name');
  await expect(sheet(page)).toContainText('The Agent has your message');
  expect(calls.runs).toEqual([{ action: 'continue', body: expect.objectContaining({ mode: 'steer', prompt: 'Keep the old name' }) }]);
  expect(calls.sent).toEqual([]);
});

test('an idle Agent starts a round only after the button and the confirmation', async ({ page }) => {
  const calls = await installCardChat(page);
  await page.setViewportSize(WIDE);
  await openCard(page);
  await chooseRecipient(page, 'card-agent');
  await send(page, 'Use the new name');
  const start = page.getByRole('button', { name: 'Start a new round with it' });
  await expect(start).toBeVisible();
  expect(calls.runs).toEqual([]);

  await start.click();
  await page.getByRole('button', { name: 'Start a new round', exact: true }).click();
  await expect.poll(() => calls.runs).toEqual([{ action: 'continue', body: expect.objectContaining({ mode: 'continue', prompt: 'Use the new name' }) }]);
  await expect(start).toBeHidden();
});

test('a card opens without the chat where there is no room beside it', async ({ page }) => {
  await installCardChat(page);
  await page.setViewportSize({ width: 800, height: 900 });
  await openCard(page);
  await expect(sheet(page)).toBeHidden();

  await page.setViewportSize(PHONE);
  await page.reload();
  await cardReady(page);
  await expect(sheet(page)).toBeHidden();
  await chatButton(page).click();
  await expect(sheet(page)).toBeVisible();
  const box = (await sheet(page).boundingBox())!;
  expect(Math.round(box.width)).toBe(PHONE.width);
  // A phone keyboard takes the lower 300 px or so; the browser shrinks the view to what is left.
  await page.setViewportSize({ width: PHONE.width, height: PHONE.height - 300 });
  await page.getByTestId('chat-input').focus();
  await expect(page.getByTestId('chat-input')).toBeInViewport({ ratio: 1 });
  await expect(page.getByRole('button', { name: 'Send', exact: true })).toBeInViewport({ ratio: 1 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(PHONE.width);
});

for (const [pane, size, theme] of [['code', WIDE, 'light'], ['cost', WIDE, 'light'], ['code', WIDE, 'dark'],
  ['code', PHONE, 'light'], ['cost', PHONE, 'light']] as const) {
  test(`picture of ${pane} at ${size.width} px in ${theme}`, async ({ page }, info) => {
    await installCardChat(page);
    await page.setViewportSize(size);
    await openCard(page);
    await openPane(page, pane);
    // On a phone the list of files starts closed.
    if (pane === 'code' && size === PHONE) await page.getByTestId('code-list-toggle').click();
    if (pane === 'code') await page.getByRole('treeitem', { name: /TeamPresentation\.cs/ }).click();
    if (size === PHONE) await chatButton(page).click();
    await expect(recipient(page)).toHaveText(pane === 'code' ? 'Quinn, Quality lead' : 'Cora, Cost controller');
    if (pane === 'code') await expect(about(page)).toHaveText('About TeamPresentation.cs');
    await setSettledTheme(page, theme);
    await expect.poll(() => page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(size.width);
    const dir = join(process.env.JOB_RESULTS_DIR?.trim() || info.outputDir, 'after');
    mkdirSync(dir, { recursive: true });
    await page.screenshot({ path: join(dir, `${pane}-${size.width}-${theme}.png`), animations: 'disabled' });
  });
}
