import { expect, test, type Page, type Route } from '@playwright/test';
import { SPOKEN, mockLook } from '../helpers/look-and-voice';
import { mockConnectedHub } from '../helpers/mocked-shell';
import { expectNoHorizontalOverflow, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { sounding } from '../helpers/round-sound';

/**
 * AGT-5611: a click on the picture or the name of a member opens a small menu
 * in the chat and on the Team page. The backend is mocked, every sound is a
 * silent file. Screenshots go to `JOB_RESULTS_DIR/member-menu/`.
 */

const store = phoneCapture('member-menu');
const JORDAN = { instanceId: 'TMI-4', handle: '@jordan', name: 'Jordan', role: 'Quality lead' };
const AVERY = { instanceId: 'TMI-7', handle: '@avery', name: 'Avery', role: 'Design lead' };
const AT = '2026-12-28T07:30:00Z';

const instance = (id: string, name: string, roleId: string) => ({
  teamMemberId: roleId, instanceId: id, roleId, name, displayName: name, handle: `@${name.toLowerCase()}`, state: 'active',
  place: { kind: 'project', id: 'PROJ-001' }, activationRevision: 1, descriptorRevision: '1', attributes: {}, settings: {}, allowance: {}, history: [], presentation: null,
});
const said = (id: string, author: typeof JORDAN, text: string) => ({
  id, ts: AT, role: 'orchestrator', text, memberInstanceId: author.instanceId, memberHandle: author.handle, memberName: author.name, memberRole: author.role,
});

async function mock(page: Page): Promise<string[]> {
  const { traffic } = await mockLook(page);
  const answer = (body: unknown) => (route: Route) => route.fulfill({ json: body });
  const instances = [instance('TMI-4', 'Jordan', 'quality-lead'), instance('TMI-7', 'Avery', 'design-lead')];
  await mockConnectedHub(page);
  await page.route('**/api/workspaces/ws-default/team-members', answer({ workspaceId: 'ws-default', modelCategories: [], teamMembers: [], instances }));
  await page.route('**/api/workspaces/ws-default/team-members/budget', answer({ poolTokens: 4_000_000, usedTokens: 100_000, teamMembers: {} }));
  await page.route('**/api/workspaces/ws-default/team-members/instances', answer(instances));
  await page.route('**/api/workspaces/ws-default/team-members/brief**', answer({
    team: { state: 'working', permission: 'valid', permissionEndsAt: '2027-01-03T08:00:00Z', canRenew: true, members: 2, workingMembers: 2 },
    goals: [], members: [JORDAN, AVERY].map(member => ({ id: member.instanceId, name: member.name, role: member.role, department: 'quality', state: 'working' })),
    activity: [
      { at: AT, member: 'TMI-4', text: 'The sign-in test runs again.', result: 'accepted' },
      { at: AT, member: 'TMI-7', text: 'The buttons follow the design rules.', result: 'nothing-to-do' }],
    today: 2, proposalsOpen: 0, week: { used: 100_000, limit: 4_000_000 }, next: [],
  }));
  await page.route(/\/api\/runner\/[^?]+\/orchestrator-chat(?:\?.*)?$/, answer({ project: 'Fixture Project', opinionGroups: [], turns: [
    { id: 'q1', ts: AT, role: 'user', text: 'Can we release today?' },
    said('a1', JORDAN, 'Two tests are open. Both are in the sign-in.'),
    said('a2', AVERY, 'The new page is ready from my side.')] }));
  await page.route('**/orchestrator-chat/recipient', answer({ recipient: JORDAN, reason: 'conversation', candidates: [JORDAN, AVERY], unavailable: [] }));
  return traffic.errors;
}

const rows = (page: Page) => page.getByTestId('member-menu-panel').getByRole('menuitem');

/** The four rows of the menu, "Listen" with the marked text, and the way of each other row. */
async function useMenu(page: Page, place: string, theme: string, open: () => Promise<void>): Promise<void> {
  const size = `${page.viewportSize()!.width}-${theme}`;
  await open();
  await expect(rows(page)).toHaveText(['Listen', 'Report', 'Team', 'Look and voice']);
  const [name, menu] = await Promise.all([page.locator('[aria-expanded="true"][data-testid="member-button"], [data-testid="conversation-message-author"][aria-haspopup]').first().boundingBox(),
    page.getByTestId('member-menu-panel').boundingBox()]);
  expect(Math.abs(menu!.x - name!.x), 'the menu begins under the name').toBeLessThan(2);
  await expectNoHorizontalOverflow(page, `${place}: menu`);
  await store(page, `${place}-menu-${size}`);

  expect(await sounding(page), 'no sound without a click').toBe(0);
  await page.getByTestId('member-menu-item-listen').click();
  const listen = page.getByTestId('member-listen');
  await expect(listen).toContainText(SPOKEN[0]);
  await expect.poll(() => sounding(page), 'the choice starts the sound').toBe(1);
  await expectNoHorizontalOverflow(page, `${place}: listen`);
  await store(page, `${place}-listen-${size}`);
  await page.keyboard.press('Escape');
  await expect(listen).toHaveCount(0);
  await expect.poll(() => sounding(page), 'closing the window ends the sound').toBe(0);
}

async function follow(page: Page, address: string, open: () => Promise<void>): Promise<void> {
  for (const [row, target] of [
    ['report', /#\/apps\/morning-round\/PROJ-001\/quality-lead/], ['team', /#\/workspace\/team\/TMI-4/], ['look', /#\/apps\/look-and-voice\/PROJ-001\/TMI-4/],
  ] as const) {
    await page.goto(address);
    await page.reload();
    await open();
    await page.getByTestId(`member-menu-item-${row}`).click();
    await expect(page).toHaveURL(target);
  }
}

test.use({ timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce' });
test.setTimeout(120_000);

for (const width of [1440, 390]) {
  test.describe(`at ${width} px`, () => {
    test.use({ viewport: { width, height: 900 } });

    for (const theme of ['light', 'dark'] as const) {
      test(`the chat opens the menu of a member, in ${theme}`, async ({ page }) => {
        const errors = await mock(page);
        await setTheme(page, theme);
        const open = async () => {
          const conversation = page.getByTestId('orchestrator-conversation');
          const more = page.getByTestId('studio-topbar-more');
          await expect(page.getByTestId('orch-side-sheet-toggle').or(more).or(conversation).first()).toBeVisible({ timeout: 60_000 });
          if (!await conversation.isVisible()) {
            if (await more.isVisible()) await more.click();
            await page.getByTestId('orch-side-sheet-toggle').click();
          }
          await conversation.getByTestId('conversation-message-author').filter({ hasText: 'Jordan' }).click({ timeout: 60_000 });
        };
        await page.goto('/');
        await useMenu(page, 'chat', theme, open);
        // The picture opens the same menu, and the person who asked has none.
        const conversation = page.getByTestId('orchestrator-conversation');
        await conversation.locator('cac-participant-avatar').filter({ hasText: 'J' }).first().click();
        await expect(rows(page)).toHaveCount(4);
        await page.keyboard.press('Escape');
        if (theme === 'light') await follow(page, '/', open);
        expect(errors).toEqual([]);
      });

      test(`the Team page opens the menu of a member, in ${theme}`, async ({ page }) => {
        const errors = await mock(page);
        await setTheme(page, theme);
        const address = '/#/workspace/team';
        const row = page.getByTestId('work-activity-row');
        const open = () => row.first().getByTestId('member-button').click({ timeout: 60_000 });
        await page.goto(address);
        await useMenu(page, 'team', theme, open);
        await row.first().getByTestId('member-picture-button').click();
        await expect(rows(page)).toHaveCount(4);
        await page.keyboard.press('Escape');
        if (theme === 'light') await follow(page, address, open);
        expect(errors).toEqual([]);
      });
    }

    test('a member outside the round has a sentence instead of a player, and its report is on its page', async ({ page }) => {
      await mock(page);
      await page.goto('/#/workspace/team');
      const open = () => page.getByTestId('work-activity-row').nth(1).getByTestId('member-button').click({ timeout: 60_000 });
      await open();
      await page.getByTestId('member-menu-item-listen').click();
      await expect(page.getByTestId('member-listen-none')).toHaveText('Avery has no text to hear, because only the six members of the morning round speak.');
      await page.keyboard.press('Escape');
      await open();
      await page.getByTestId('member-menu-item-report').click();
      await expect(page).toHaveURL(/#\/workspace\/team\/TMI-7/);
    });
  });
}
