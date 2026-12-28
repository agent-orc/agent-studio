import { expect, test, type Page } from '@playwright/test';
import type { RoundAnswer } from '../../src/app/features/sub-apps/morning-round/models/round-record';
import { PHONES, boardTraffic, expectNoHorizontalOverflow, json, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { MANIFEST, TEAM, expectTouchTargets, mockRound, openRound, unlisted, type Traffic } from '../helpers/morning-round';
import { RoundChat } from '../helpers/round-chat';

/**
 * AGT-5551: "Ask the team" on the start page of the morning round. The chief of staff answers, and one
 * tap asks the colleague it names. The chat is mocked and the spec moves its turns on. Screenshots at
 * 1440 and 390 px in light and dark go to `JOB_RESULTS_DIR/morning-round-team/`.
 */

const DESKTOP = { viewport: { width: 1440, height: 1200 } };
const PHONE = { viewport: PHONES[0], hasTouch: true, isMobile: true };
const store = phoneCapture('morning-round-team');
const QUESTION = 'Which bug do we fix first?';
const PROVEN = { mark: { mark: 'proven' as const, sources: [{ kind: 'card' as const, ref: 'FIX-31' }] } };
const ROUND: RoundAnswer = {
  date: '2026-12-28',
  members: TEAM.map((member, index) => ({
    roleId: member.role, instanceId: `TMI-${index + 1}`, state: 'written', changedAtUtc: '2026-12-28T06:40:00Z',
    text: { writtenAtUtc: '2026-12-28T06:40:00Z', say: member.says, mark: 'proven', details: [], sources: [{ kind: 'card', ref: `FIX-${31 + index}` }], questions: [], decisionNotes: [], facts: [] },
  })),
};
const EXCERPT = TEAM.map((member, index) =>
  `${member.name}, ${{ 'chief-of-staff': 'Chief of staff', 'release-manager': 'Release manager', 'deployment-hosting': 'Deployment and hosting', 'quality-lead': 'Quality lead', 'review-lead': 'Review', 'cost-controller': 'Cost controller' }[member.role]}: ${member.says} (proven; sources: card FIX-${31 + index})`).join('\n');

/** A handover from one member of the team to another, by their place in it. */
const handover = (from: number, to: number, reason: string) => ({ handover: {
  fromInstanceId: `TMI-${from}`, toInstanceId: `TMI-${to}`, reason, summary: QUESTION,
  fromHandle: `@${TEAM[from - 1].name.toLowerCase()}`, toHandle: `@${TEAM[to - 1].name.toLowerCase()}`, toName: TEAM[to - 1].name,
} });

async function openStart(page: Page, absent: readonly string[] = [], setUp: (chat: RoundChat) => void = () => undefined): Promise<{ chat: RoundChat; traffic: Traffic }> {
  const traffic = await mockRound(page, absent);
  await page.route(/\/morning-round(?:\?.*)?$/, route => json(route, ROUND));
  await page.route('**/api/tasks/reference-status', route => json(route, { items: (route.request().postDataJSON() as { keys: string[] }).keys
    .map(key => ({ key, exists: true, taskKey: key, title: key, lane: '3-progress', projectId: 'PROJ-001' })) }));
  const chat = await RoundChat.open(page);
  setUp(chat);
  await openRound(page);
  await expect(page.getByTestId('morning-round-ask-text')).toBeVisible();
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
      const capture = async (page: Page, name: string) => {
        await page.getByTestId('sub-app-page').evaluate(frame => { frame.scrollTop = frame.scrollHeight; });
        await expectNoHorizontalOverflow(page, name);
        if (width === 390) await expectTouchTargets(page, name);
        await store(page, `${name}-${width}-${theme}`);
      };

      test(`question, answer and handover in ${theme}`, async ({ page }) => {
        await setTheme(page, theme);
        const { chat, traffic } = await openStart(page);
        await capture(page, 'after');
        await ask(page);
        await expect(item(page)).toHaveAttribute('data-state', 'running');
        chat.step('Read card FIX-31');
        chat.say('Two bugs are open, both in the sign-in.');
        await expect(item(page)).toContainText('Two bugs are open');
        await capture(page, 'running');
        chat.finish('Two bugs are open, both in the sign-in. Jordan knows which one hurts more.', { ...PROVEN, ...handover(1, 4, 'Jordan looked at both bugs this morning.') });
        await expect(page.getByTestId('morning-round-ask-continue')).toBeVisible();
        await capture(page, 'offer');
        await page.getByTestId('morning-round-ask-continue').click();
        await expect(item(page, 1)).toHaveAttribute('data-state', 'running');
        chat.finish('**FIX-31** first. It blocks the sign-in with a second device.', PROVEN, 'TMI-4');
        await expect(item(page, 1)).toHaveAttribute('data-state', 'answered');
        await capture(page, 'colleague');
        expectOnlyListed(traffic);
      });

      test(`no chief of staff in ${theme}`, async ({ page }) => {
        await setTheme(page, theme);
        await openStart(page, ['chief-of-staff']);
        await capture(page, 'no-chief');
      });
    }
  });
}

test.describe('desktop at 1440 px', () => {
  test.use(DESKTOP);

  test('the chief of staff answers for the team with the round as context', async ({ page }) => {
    const { chat, traffic } = await openStart(page);
    await expect(page.getByTestId('morning-round-ask').getByRole('heading', { name: 'Ask the team' })).toBeVisible();
    await ask(page);
    await expect(item(page).getByTestId('morning-round-ask-state')).toContainText('Rowan answers');
    expect(chat.bodies).toEqual([{
      text: QUESTION, recipient: { instanceId: 'TMI-1' },
      navigationContext: { pageRef: 'apps/morning-round/fixture-project/all', pageTitle: 'Morning round: the whole team', pageExcerpt: EXCERPT },
    }]);
    chat.finish('FIX-31 goes first.', PROVEN);
    await expect(item(page).getByTestId('morning-round-ask-by')).toHaveText('Answered by Rowan');
    await expect(item(page).getByTestId('morning-round-mark')).toHaveText('Proven');
    await expect(page.getByTestId('morning-round-ask-offer')).toHaveCount(0);
    expect(chat.bodies, 'one question, one turn').toHaveLength(1);

    // The page of the chief of staff has its own questions.
    await page.getByTestId('morning-round-nav-chief-of-staff').click();
    await expect(page.getByTestId('morning-round-ask')).toContainText('Ask Rowan');
    await expect(item(page)).toHaveCount(0);
    await page.goBack();
    await expect(item(page)).toContainText('goes first.');
    expectOnlyListed(traffic);
  });

  test('one tap asks the colleague, and a second colleague is the last one', async ({ page }) => {
    const { chat, traffic } = await openStart(page);
    await ask(page);
    await expect(item(page)).toHaveAttribute('data-state', 'running');
    chat.finish('Jordan knows more.', { ...PROVEN, ...handover(1, 4, 'Jordan looked at both bugs.') });
    const offer = page.getByTestId('morning-round-ask-continue');
    await expect(offer).toHaveText('Ask Jordan');
    await expect(page.getByTestId('morning-round-ask-offer')).toContainText('Jordan looked at both bugs.');
    // Several polls of the page later nobody else was asked.
    await page.waitForTimeout(2_500);
    expect(chat.bodies, 'no second turn before the tap').toHaveLength(1);

    const { id } = chat.transcript.at(-1)!;
    await offer.click();
    await expect(item(page, 1).getByTestId('morning-round-ask-state')).toContainText('Jordan answers');
    expect(chat.bodies).toHaveLength(2);
    expect(chat.bodies[1]).toMatchObject({ handover: { turnId: id }, navigationContext: { pageRef: 'apps/morning-round/fixture-project/all' } });
    expect(chat.bodies[1]).not.toHaveProperty('recipient');
    chat.finish('FIX-31, but Riley knows how long the review takes.', { ...PROVEN, ...handover(4, 5, 'Riley measures the review.') }, 'TMI-4');
    await expect(item(page, 1).getByTestId('morning-round-ask-by')).toHaveText('Answered by Jordan');
    await expect(offer).toHaveText('Ask Riley');
    await offer.click();
    await expect(item(page, 2)).toHaveAttribute('data-state', 'running');
    chat.finish('Seven hours.', { ...PROVEN, ...handover(5, 6, 'Quinn knows the cost.') }, 'TMI-5');
    await expect(item(page, 2)).toHaveAttribute('data-state', 'answered');
    await expect(offer).toHaveCount(0);

    // The next question goes to the chief of staff again.
    await ask(page, 'And the week?');
    await expect(item(page, 3)).toHaveAttribute('data-state', 'running');
    expect(chat.bodies[3]).toMatchObject({ text: 'And the week?', recipient: { instanceId: 'TMI-1' } });
    expectOnlyListed(traffic);
  });

  for (const [name, absent, paused] of [['missing', ['chief-of-staff'], false], ['paused', [], true]] as const) {
    test(`with the chief of staff ${name} the Studio chat answers, and the page says so`, async ({ page }) => {
      const { chat, traffic } = await openStart(page, absent, fake => { if (paused) fake.unavailable['TMI-1'] = 'paused'; });
      await expect(page.getByTestId('morning-round-ask')).toContainText('No chief of staff is active in Fixture Project. Your question goes to the Studio chat.');
      await ask(page);
      await expect(item(page).getByTestId('morning-round-ask-state')).toContainText('The Studio chat answers');
      expect(chat.bodies).toMatchObject([{ text: QUESTION, recipient: { instanceId: null } }]);
      chat.finish('FIX-31 goes first.');
      await expect(item(page).getByTestId('morning-round-ask-by')).toHaveText('Answered by the Studio chat');
      await expect(page.getByTestId('morning-round-ask-offer')).toHaveCount(0);
      expectOnlyListed(traffic);
    });
  }
});
