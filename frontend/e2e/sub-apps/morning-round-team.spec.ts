import { expect, test, type Page } from '@playwright/test';
import type { RoundAnswer } from '../../src/app/features/sub-apps/morning-round/models/round-record';
import { PHONES, boardTraffic, expectNoHorizontalOverflow, json, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { MANIFEST, TEAM, expectTouchTargets, mockRound, openRound, unlisted } from '../helpers/morning-round';
import { RoundChat } from '../helpers/round-chat';

/** The server runs the queue. Only a new question, a manual addition or Stop sends a command. */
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

function speaker(index: number) {
  const colleague = TEAM[index];
  return { instanceId: `TMI-${index + 1}`, name: colleague.name, role: colleague.role, portraitUrl: `assets/portraits/${colleague.role}.svg` };
}

async function openStart(page: Page, chief = true) {
  const traffic = await mockRound(page, chief ? [] : ['chief-of-staff']);
  await page.route(/\/morning-round(?:\?.*)?$/, route => json(route, ROUND));
  await page.route('**/api/tasks/reference-status', route => json(route, { items: (route.request().postDataJSON() as { keys: string[] }).keys
    .map(key => ({ key, exists: true, taskKey: key, title: key, lane: '3-progress', projectId: 'PROJ-001' })) }));
  await RoundChat.open(page);
  const commands: Record<string, unknown>[] = [];
  const completed = { member: chief ? speaker(0) : null, status: 'completed', text: 'Start with the sign-in bug. It affects both devices.', ...PROVEN };
  const skipped = { member: speaker(5), status: 'skipped', reason: 'The fix has no effect on costs.' };
  const server = {
    question: null as { id: string; text: string; running: boolean; answers: object[] } | null,
    advance(): void {
      server.question = { id: 'q1', text: QUESTION, running: true, answers: [
        completed, { member: speaker(3), status: 'running' }, { member: speaker(4), status: 'waiting' }, skipped,
      ] };
    },
    complete(): void {
      server.question = { id: 'q1', text: QUESTION, running: false, answers: [
        completed, { member: speaker(3), status: 'failed', reason: 'No budget left.' },
        { member: speaker(4), status: 'completed', text: 'The review can start today.', ...PROVEN }, skipped,
      ] };
    },
  };
  await page.route('**/orchestrator-chat/team-question', route => {
    if (route.request().method() === 'POST') {
      const command = route.request().postDataJSON() as Record<string, unknown>;
      commands.push(command);
      if (command.text) server.advance();
      if (command.askInstanceId) server.question!.answers.splice(-1, 1, {
        member: speaker(5), status: 'completed', text: 'Nothing to add.',
      });
      if (command.stop) server.question = { ...server.question!, running: false, answers: [
        completed, { member: speaker(3), status: 'stopped' }, { member: speaker(4), status: 'stopped' }, skipped,
      ] };
    }
    return json(route, { question: server.question });
  });
  await openRound(page);
  await expect(page.getByTestId('morning-round-ask-text')).toBeVisible();
  return { server, commands, traffic };
}

async function ask(page: Page, question = QUESTION): Promise<void> {
  await page.getByTestId('morning-round-ask-text').fill(question);
  await page.getByTestId('morning-round-ask-send').click();
}

const rows = (page: Page) => page.getByTestId('morning-round-team-answer');

function expectOnlyListed(traffic: Awaited<ReturnType<typeof mockRound>>): void {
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

      test(`one member answers and another is next in ${theme}`, async ({ page }) => {
        await setTheme(page, theme);
        const { commands, traffic } = await openStart(page);
        await ask(page);
        await expect(rows(page).nth(1)).toContainText('Answering');
        await expect(rows(page).nth(2)).toContainText('Next');
        await expect(rows(page).last()).toContainText('no effect on costs');
        await expect(rows(page).first().getByTestId('morning-round-mark')).toHaveText('Proven');
        await capture(page, 'after');
        await expect(page.getByRole('button', { name: `Ask ${TEAM[5].name} too` })).toBeVisible();
        expect(commands).toEqual([{ text: QUESTION, navigationContext: {
          pageRef: 'apps/morning-round/fixture-project/all', pageTitle: 'Morning round: the whole team', pageExcerpt: EXCERPT,
        } }]);
        await page.getByTestId('morning-round-team-stop').click();
        await expect(rows(page).nth(2)).toContainText('Stopped');
        await expect(page.getByTestId('morning-round-team-stop')).toHaveCount(0);
        await capture(page, 'stopped');
        expect(commands.at(-1)).toEqual({ questionId: 'q1', stop: true });
        expectOnlyListed(traffic);
      });
    }
  });
}

test.describe('desktop at 1440 px', () => {
  test.use(DESKTOP);

  test('the Studio chat chooses and the page reads the finished answers after reopening', async ({ page }) => {
    const { server, commands, traffic } = await openStart(page, false);
    await ask(page);
    await expect(rows(page).first()).toContainText('Studio chat');
    const address = page.url();
    await page.goto('about:blank');
    server.complete();
    await page.goto(address);
    await expect(rows(page).nth(1)).toContainText('No budget left.');
    await expect(rows(page).nth(2)).toContainText('The review can start today.');
    await expect(rows(page).nth(2).getByTestId('morning-round-mark')).toHaveText('Proven');
    expect(commands).toHaveLength(1);
    const extra = page.getByRole('button', { name: `Ask ${TEAM[5].name} too` });
    await extra.click();
    await expect(extra).toHaveCount(0);
    await expect(rows(page).last()).toContainText('Nothing to add.');
    expect(commands[1]).toEqual({ questionId: 'q1', askInstanceId: speaker(5).instanceId });
    expectOnlyListed(traffic);
  });
});
