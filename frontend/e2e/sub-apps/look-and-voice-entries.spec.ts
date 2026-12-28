import { expect, test } from '@playwright/test';
import { mockTeamPages, teamDefinition } from '../helpers/look-and-voice';
import { PHONES, phoneCapture, setTheme } from '../helpers/mobile-phone';

const STAGE = process.env['LOOK_STAGE'] ?? 'after';
const capture = phoneCapture('look-and-voice-entries');
const LOOK = { presentationStyle: { set: 'flowers' }, memberSettings: { 'TMI-1': { presentation: { answerLength: { chat: 2, alert: 1 } } } } };

for (const theme of ['light', 'dark'] as const) {
  for (const { width, height } of [{ width: 1440, height: 900 }, PHONES[0]]) {
    test(`captures at ${width} px, ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height });
      await setTheme(page, theme);
      const boot = await mockTeamPages(page, teamDefinition(LOOK));
      await page.goto('/#/workspace/team?tab=people');
      const panel = page.getByTestId('team-member-details');
      await page.getByTestId('team-node-TMI-1').click();
      await expect(panel).toBeVisible();
      await panel.scrollIntoViewIfNeeded();
      await panel.evaluate(element => element.scrollIntoView({ block: 'end' }));
      await capture(page, `team-panel/${STAGE}-${width}-${theme}`);
      await page.goto('/#/projects/fixture-project/settings/general');
      const card = page.getByTestId('project-settings-team');
      await expect(card).toBeVisible();
      await card.evaluate(element => element.scrollIntoView({ block: 'center' }));
      await capture(page, `settings-card/${STAGE}-${width}-${theme}`);
      expect(boot.errors).toEqual([]);
    });
  }
}
