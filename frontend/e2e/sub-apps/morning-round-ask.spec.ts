import { expect, test, type Page } from '@playwright/test';
import type { RoundAnswer, RoundStoredText } from '../../src/app/features/sub-apps/morning-round/models/round-record';
import { PHONES, boardTraffic, expectNoHorizontalOverflow, json, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { MANIFEST, expectTouchTargets, mockRound, openRound, unlisted, type Traffic } from '../helpers/morning-round';
import { RoundChat } from '../helpers/round-chat';

/**
 * AGT-5546: a question typed on a member's page (`#/apps/morning-round/<project>/<role>`) goes to the
 * project chat and its answer appears here while it is written. The chat is mocked and the spec moves
 * its turns on. Screenshots at 1440 and 390 px in light and dark go to `JOB_RESULTS_DIR/morning-round-ask/`.
 */

const DESKTOP = { viewport: { width: 1440, height: 900 } };
const PHONE = { viewport: PHONES[0], hasTouch: true, isMobile: true };
const JORDAN = 'TMI-4';
const store = phoneCapture('morning-round-ask');
const address = (role = 'quality-lead') => `/#/apps/morning-round/fixture-project/${role}`;
const QUESTION = 'Which of the two do we fix first?';

const TEXT: RoundStoredText = {
  writtenAtUtc: '2026-12-28T06:40:00Z', say: 'Both new bugs sit in the sign-in.', mark: 'proven', details: ['Neither has a test.'],
  sources: [{ kind: 'card', ref: 'FIX-31' }], decisionNotes: [], facts: [],
  questions: [
    { question: 'Why did no test find it?', answer: 'Every test signs in once.', mark: 'derived', sources: [{ kind: 'goal', ref: 'GOAL-1' }] },
    { question: 'How many people are affected?', answer: 'Nobody measures it.', mark: 'unknown', sources: [] },
  ],
};
const PROVEN = { mark: { mark: 'proven' as const, sources: [{ kind: 'card' as const, ref: 'FIX-31' }] } };

async function openMember(page: Page, setUp: (chat: RoundChat) => void = () => undefined): Promise<{ chat: RoundChat; traffic: Traffic }> {
  const traffic = await mockRound(page);
  await page.route(/\/morning-round(?:\?.*)?$/, route => json(route,
    { date: '2026-12-28', members: [{ roleId: 'quality-lead', instanceId: JORDAN, state: 'written', changedAtUtc: TEXT.writtenAtUtc, text: TEXT }] } satisfies RoundAnswer));
  await page.route('**/api/tasks/reference-status', route => json(route, { items: (route.request().postDataJSON() as { keys: string[] }).keys
    .map(key => ({ key, exists: true, taskKey: key, title: key, lane: '3-progress', projectId: 'PROJ-001' })) }));
  const chat = await RoundChat.open(page);
  setUp(chat);
  await openRound(page, address());
  return { chat, traffic };
}

async function ask(page: Page, question = QUESTION): Promise<void> {
  await page.getByTestId('morning-round-ask-text').fill(question);
  await page.getByTestId('morning-round-ask-send').click();
}

const item = (page: Page, at = 0) => page.getByTestId('morning-round-ask-item').nth(at);

function expectOnlyListed(traffic: Traffic): void {
  expect(unlisted(traffic, [...MANIFEST.reads, ...MANIFEST.actions]), 'every request is in the manifest').toEqual([]);
  expect(boardTraffic(traffic), 'board, task list or live board connection').toEqual([]);
  expect(traffic.errors).toEqual([]);
}

test.use({ timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce' });

for (const [width, options] of [[1440, DESKTOP], [390, PHONE]] as const) {
  test.describe(`screenshots at ${width} px`, () => {
    test.use(options);
    for (const theme of ['light', 'dark'] as const) {
      test(`every state of a question in ${theme}`, async ({ page }) => {
        await setTheme(page, theme);
        const { chat, traffic } = await openMember(page);
        await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
        const capture = async (name: string) => {
          await page.getByTestId('morning-round-ask').evaluate(panel => panel.scrollIntoView({ block: 'center' }));
          await expectNoHorizontalOverflow(page, name);
          if (width === 390) await expectTouchTargets(page, name);
          await store(page, `${name}-${width}--${theme}`);
        };
        await capture('ready');
        await ask(page);
        await expect(item(page)).toHaveAttribute('data-state', 'running');
        for (const label of ['Read card FIX-31', 'Read card FIX-32', 'Search the tests for the sign-in', 'Read the last deploy']) chat.step(label);
        chat.say('I looked at both cards. They touch the same form.');
        await expect(item(page)).toContainText('They touch the same form.');
        await capture('running');
        chat.finish('**FIX-31.** It blocks the sign-in with a second device. FIX-32 only shows a wrong text, so it can wait for the next deploy.', {
          ...PROVEN, handover: { fromInstanceId: JORDAN, toInstanceId: 'TMI-2', fromHandle: '@jordan', toHandle: '@casey', reason: 'Casey decides when it goes out.', summary: 'x' },
        });
        await expect(item(page)).toHaveAttribute('data-state', 'answered');
        await expect(page.getByTestId('morning-round-ask').getByTestId('morning-round-lane')).toBeVisible();
        await capture('answered');
        chat.begin({ text: 'A question from the chat', recipient: { instanceId: 'TMI-1' } });
        await ask(page, 'And how many people are affected?');
        await expect(item(page, 1)).toHaveAttribute('data-state', 'waiting');
        await capture('waiting');
        chat.fail('The model is not available.');
        await expect(page.getByTestId('morning-round-ask-now')).toBeVisible({ timeout: 15_000 });
        await page.getByTestId('morning-round-ask-now').click();
        await expect(item(page, 1)).toHaveAttribute('data-state', 'running');
        chat.fail('The model is not available. Try again in a few minutes.');
        await expect(item(page, 1)).toHaveAttribute('data-state', 'failed');
        await capture('failed');
        chat.unavailable[JORDAN] = 'paused';
        await page.reload();
        await expect(page.getByTestId('morning-round-ask-refusal')).toBeVisible();
        await capture('paused');
        expectOnlyListed(traffic);
      });
    }
  });
}

test.describe('desktop at 1440 px', () => {
  test.use(DESKTOP);

  test('the answer appears while it is written and ends with its mark', async ({ page }) => {
    const { chat, traffic } = await openMember(page);
    await expect(page.getByTestId('morning-round-ask-chat')).toHaveCount(0);
    await expect(page.getByTestId('morning-round-ask-send')).toBeDisabled();
    await page.getByTestId('morning-round-prepared-question').last().click();
    await page.getByTestId('morning-round-ask-text').fill(QUESTION);
    await page.getByTestId('morning-round-ask-text').press('Enter');

    await expect(item(page).getByTestId('morning-round-ask-state')).toContainText('Jordan answers');
    await expect(page.getByTestId('morning-round-ask-text')).toHaveValue('');
    expect(chat.bodies).toEqual([{
      text: QUESTION, recipient: { instanceId: JORDAN },
      navigationContext: {
        pageRef: 'apps/morning-round/fixture-project/quality-lead', pageTitle: 'Morning round: Jordan, Quality lead',
        pageExcerpt: 'Jordan says: Both new bugs sit in the sign-in.\nOpened question: How many people are affected?\nPrepared answer: Nobody measures it.',
      },
    }]);
    chat.step('Read card FIX-31');
    await expect(page.getByTestId('morning-round-ask-step')).toHaveText('Read card FIX-31');
    chat.say('I look at both cards.');
    await expect(item(page)).toContainText('I look at both cards.');
    await expect(item(page).getByTestId('morning-round-mark')).toHaveCount(0);
    await expect(page.getByTestId('morning-round-ask-unmarked')).toHaveCount(0);

    chat.finish('**FIX-31** goes first.', PROVEN);
    await expect(item(page).getByTestId('morning-round-mark')).toHaveText('Proven');
    await expect(item(page).getByRole('link', { name: 'FIX-31', exact: true })).toHaveAttribute('href', /\/tasks\/FIX-31$/);
    await expect(item(page).locator('strong')).toContainText('FIX-31');
    await expect(item(page)).not.toContainText('I look at both cards.');
    await expect(page.getByTestId('morning-round-ask-step')).toHaveCount(0);
    await page.getByTestId('morning-round-ask-steps').click();
    await expect(page.getByTestId('morning-round-ask-step')).toHaveCount(1);

    // The answers stay while the person looks at another member.
    await page.getByTestId('morning-round-next').click();
    await expect(page.getByTestId('morning-round-ask')).toContainText('Ask Riley');
    await expect(item(page)).toHaveCount(0);
    await page.goBack();
    await expect(item(page)).toContainText('goes first.');
    expectOnlyListed(traffic);
    // Without the board a chip in the text could not open its card, so only the source is a link.
    await expect(item(page).locator('app-task-reference-microcard')).toHaveCount(0);
  });

  test('an answer without a valid mark says so', async ({ page }) => {
    const { chat } = await openMember(page);
    await ask(page);
    await expect(item(page)).toHaveAttribute('data-state', 'running');
    chat.finish('Nobody measures it.');
    await expect(page.getByTestId('morning-round-ask-unmarked')).toHaveText('Not marked');
  });

  test('Stop ends the answer and keeps what was written', async ({ page }) => {
    const { chat } = await openMember(page);
    await ask(page);
    await expect(item(page)).toHaveAttribute('data-state', 'running');
    chat.say('First I look at the sign-in.');
    await expect(item(page)).toContainText('First I look at the sign-in.');
    await page.getByTestId('morning-round-ask-stop').click();
    await expect(item(page).getByTestId('morning-round-ask-state')).toHaveText('Stopped');
    await expect(item(page)).toContainText('First I look at the sign-in.');
    await expect(page.getByTestId('morning-round-ask-stop')).toHaveCount(0);
    await expect(page.getByTestId('morning-round-ask-unmarked')).toHaveCount(0);
  });

  test('a question waits for the answer before it, and can be taken back', async ({ page }) => {
    const { chat, traffic } = await openMember(page, fake => fake.begin({ text: 'From the chat', recipient: { instanceId: 'TMI-2' } }));
    await ask(page);
    await expect(item(page).getByTestId('morning-round-ask-state')).toHaveText('Your question waits for the answer before it.');
    expect(chat.queue.map(queued => queued.request.recipient)).toEqual([{ instanceId: JORDAN }]);
    await page.getByTestId('morning-round-ask-back').click();
    await expect(item(page)).toHaveCount(0);
    await expect(page.getByTestId('morning-round-ask-text')).toHaveValue(QUESTION);
    expect(chat.queue).toEqual([]);

    await page.getByTestId('morning-round-ask-send').click();
    await expect(item(page)).toHaveAttribute('data-state', 'waiting');
    chat.finish('An answer for the chat only.');
    await expect(item(page)).toHaveAttribute('data-state', 'running');
    await expect(item(page)).not.toContainText('for the chat only');
    chat.finish('FIX-31 goes first.', PROVEN);
    await expect(item(page).getByTestId('morning-round-mark')).toHaveText('Proven');
    expectOnlyListed(traffic);
  });

  test('a waiting question that is answered between two reads is found in the chat', async ({ page }) => {
    const { chat } = await openMember(page, fake => fake.begin({ text: 'From the chat', recipient: { instanceId: 'TMI-2' } }));
    await ask(page);
    await expect(item(page)).toHaveAttribute('data-state', 'waiting');
    chat.finish('An answer for the chat only.');
    chat.finish('FIX-31 goes first.', PROVEN);
    chat.begin({ text: 'The next one of the chat', recipient: { instanceId: 'TMI-2' } });
    await expect(item(page)).toHaveAttribute('data-state', 'answered');
    await expect(item(page)).toContainText('goes first.');
  });

  test('a question stays in the queue when the answer before it fails', async ({ page }) => {
    const { chat } = await openMember(page, fake => fake.begin({ text: 'From the chat', recipient: { instanceId: 'TMI-2' } }));
    await ask(page);
    await expect(item(page)).toHaveAttribute('data-state', 'waiting');
    chat.fail('Broken.');
    await expect(item(page).getByTestId('morning-round-ask-state')).toContainText('the chat still holds your question');
    await page.getByTestId('morning-round-ask-now').click();
    await expect(item(page)).toHaveAttribute('data-state', 'running');
  });

  test('a failed turn shows the words of the chat, and a refused question is not lost', async ({ page }) => {
    const { chat } = await openMember(page, fake => { fake.refusal = 'The daily limit is used up.'; });
    await ask(page);
    await expect(page.getByTestId('morning-round-ask-error')).toHaveText('The daily limit is used up.');
    await expect(item(page).getByTestId('morning-round-ask-state')).toHaveText('Not sent');
    chat.refusal = null;
    await page.getByTestId('morning-round-ask-again').click();
    await expect(item(page)).toHaveAttribute('data-state', 'running');
    chat.fail('The model is not available.');
    await expect(page.getByTestId('morning-round-ask-error')).toHaveText('The model is not available.');
    await expect(item(page).getByTestId('morning-round-ask-state')).toHaveText('No answer');
    await expect(page.getByTestId('morning-round-ask-unmarked')).toHaveCount(0);
    await page.getByTestId('morning-round-ask-again').click();
    await expect(item(page, 1)).toHaveAttribute('data-state', 'running');
    expect(chat.bodies.map(body => body.text)).toEqual([QUESTION, QUESTION]);
  });

  test('a proposed handover goes on with the other member', async ({ page }) => {
    const { chat } = await openMember(page);
    await ask(page);
    await expect(item(page)).toHaveAttribute('data-state', 'running');
    chat.finish('That is a question for Casey.', { handover: { fromInstanceId: JORDAN, toInstanceId: 'TMI-2', fromHandle: '@jordan', toHandle: '@casey', reason: 'It is about the deploy.', summary: 'x' } });
    await expect(page.getByTestId('morning-round-ask-offer')).toContainText('@jordan proposes a handover: It is about the deploy.');
    const { id } = chat.transcript.at(-1)!;
    expect(chat.bodies, 'only a tap can start a handover').toHaveLength(1);
    await page.getByTestId('morning-round-ask-continue').click();
    await expect(item(page, 1)).toHaveAttribute('data-state', 'running');
    expect(chat.bodies.at(-1)).toMatchObject({ text: 'Continue with @casey.', handover: { turnId: id } });
    expect(chat.bodies.at(-1)).not.toHaveProperty('recipient');
    await expect(page.getByTestId('morning-round-ask-offer')).toHaveCount(0);
    chat.finish('I take it over.', PROVEN, 'TMI-2');
    await expect(page.getByTestId('morning-round-ask-by')).toHaveText('Answered by Casey');
  });

  test('a paused member takes no question, with the reason', async ({ page }) => {
    const { traffic } = await openMember(page, fake => { fake.unavailable[JORDAN] = 'paused'; });
    await expect(page.getByTestId('morning-round-ask-refusal')).toHaveText('Jordan cannot answer here: paused.');
    await expect(page.getByTestId('morning-round-ask-text')).toHaveCount(0);
    expectOnlyListed(traffic);
  });

  test('question and answer are in the project chat, also after a reload', async ({ page }) => {
    const { chat } = await openMember(page);
    await ask(page);
    await expect(item(page)).toHaveAttribute('data-state', 'running');
    chat.finish('FIX-31 goes first.', PROVEN);
    await expect(item(page)).toHaveAttribute('data-state', 'answered');
    await page.getByTestId('morning-round-ask-chat').click();
    await expect(page.getByTestId('morning-round')).toHaveCount(0);
    const dock = page.getByTestId('orch-side-sheet');
    await expect(dock).toContainText(QUESTION);
    await expect(dock).toContainText('goes first.');
    await store(page, 'chat-1440--light');
    await page.reload();
    await expect(page.getByTestId('morning-round')).toHaveCount(0);
    await page.getByTestId('orch-side-sheet-toggle').click();
    await expect(dock).toContainText(QUESTION);
    await expect(dock).toContainText('goes first.');
  });
});

test.describe('phone at 390 px', () => {
  test.use(PHONE);

  test('the project chat opens from the phone', async ({ page }) => {
    const { chat } = await openMember(page);
    await ask(page);
    await expect(item(page)).toHaveAttribute('data-state', 'running');
    chat.finish('FIX-31 goes first.', PROVEN);
    await expect(item(page)).toHaveAttribute('data-state', 'answered');
    await page.getByTestId('morning-round-ask-chat').click();
    await expect(page.getByTestId('orch-side-sheet')).toContainText(QUESTION);
    await expect(page.getByTestId('orch-side-sheet')).toContainText('goes first.');
    await store(page, 'chat-390--light');
  });
});
