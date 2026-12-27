import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { expect, test } from '@playwright/test';
import { setTheme } from '../helpers/theme';

const member = (id: string, name: string, role: string) => ({ instanceId: id, handle: `@${name.toLowerCase()}`, name, role });
const FIRST = member('member-first', 'Avery', 'Quality lead');
const GIVER = member('member-giver', 'Blake', 'Design lead');
const DECIDER = member('member-decider', 'Casey', 'Release lead');
const PANEL_WIDTH_KEY = 'atp.studio.orchestratorWidth';
const QUESTION = 'Shall we ship the importer this week?';

// AGT-5103: confirm the count and cost, read the blind group with its outcome, then override it as the owner.
for (const theme of ['light', 'dark'] as const) {
  for (const width of [1440, 390]) {
    test(`shows a second opinion with its outcome at ${width}px in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 1100 });
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      page.on('console', message => {
        if (message.type() === 'error') errors.push(message.text());
      });

      let started: object | null = null;
      let override: { expectedSteps: number; choice: string; reason: string } | null = null;
      const answer = (role: string, turnId: string, author: object, text: string, stance: string, position: string) =>
        ({ role, turnId, member: author, text, status: 'done', blind: role === 'second-opinion', verdict: { stance, position } });
      const group = () => ({
        decisionId: 'DEC-DF-7', kind: 'answer', questionTurnId: 'q1', answerTurnId: 'a1', question: QUESTION,
        at: '2026-12-20T10:01:00Z', state: 'done', outcome: 'dissent', choice: override?.choice ?? 'no',
        options: [{ id: 'yes', label: 'Yes' }, { id: 'no', label: 'No' }, { id: 'conditional', label: 'Yes, with conditions' }],
        expectedSteps: 6, minTurns: 2, maxTurns: 3, canOverride: true,
        opinions: [
          answer('first', 'a1', FIRST, 'The importer passes every check I ran on the sample files.', 'yes', 'Ship it this week.'),
          answer('second-opinion', 'o1', GIVER, 'Large files still show no progress, so people start the import twice.', 'no', 'Wait for the progress bar.'),
        ],
        decision: answer('dispute', 'd1', DECIDER, 'Double imports cost more than a week. I support Blake.', 'no', 'Ship after the progress bar.'),
        overridden: override && { choice: override.choice, reason: override.reason, at: '2026-12-20T11:00:00Z', lessonRecorded: true, replaces: 'no' },
      });
      const memberTurn = (id: string, author: typeof FIRST, text: string, opinion?: object) => ({
        id, ts: '2026-12-20T10:00:10Z', role: 'orchestrator', text, memberInstanceId: author.instanceId,
        memberHandle: author.handle, memberName: author.name, memberRole: author.role, opinion,
      });
      await page.route('**/api/runner/**/orchestrator-chat', route => route.fulfill({ json: {
        turns: [
          { id: 'q1', ts: '2026-12-20T10:00:00Z', role: 'user', text: QUESTION },
          memberTurn('a1', FIRST, 'The importer passes every check I ran on the sample files.'),
          ...(started ? [
            memberTurn('o1', GIVER, 'GIVER-ONLY-IN-GROUP', { role: 'second-opinion', questionTurnId: 'q1', decisionId: 'DEC-DF-7', turns: 2 }),
            memberTurn('d1', DECIDER, 'DECIDER-ONLY-IN-GROUP', { role: 'dispute', questionTurnId: 'q1', decisionId: 'DEC-DF-7', turns: 3 }),
          ] : []),
        ],
        opinionGroups: started ? [group()] : [],
      } }));
      await page.route('**/orchestrator-chat/recipient', route => route.fulfill({ json: {
        recipient: FIRST, reason: 'conversation', candidates: [FIRST, GIVER, DECIDER], unavailable: [],
      } }));
      await page.route('**/orchestrator-chat/opinions/preview', route => route.fulfill({ json: {
        member: FIRST, giver: GIVER, disputeDecider: DECIDER, minTurns: 1, maxTurns: 2,
        estimatedCost: { min: 0.04, max: 0.08, currency: 'USD' },
      } }));
      await page.route('**/orchestrator-chat/opinions', async route => {
        started = route.request().postDataJSON();
        await route.fulfill({ status: 202, json: { contextKey: 'project:demo', decisionId: 'DEC-DF-7' } });
      });
      await page.route('**/orchestrator-chat/opinions/DEC-DF-7/override', async route => {
        override = route.request().postDataJSON();
        await route.fulfill({ json: { contextKey: 'project:demo', decisionId: 'DEC-DF-7' } });
      });

      const results = process.env.JOB_RESULTS_DIR ?? test.info().outputDir;
      mkdirSync(results, { recursive: true });
      const sheet = page.getByTestId('orch-side-sheet');
      const capture = async (name: string) => {
        await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
        await sheet.screenshot({ path: resolve(results, `second-opinion-${name}-${width}-${theme}.png`) });
      };

      // The action shares the composer footer: Send stays inside the text field's right edge.
      const footerFits = async () => {
        const field = (await page.getByTestId('chat-input').boundingBox())!;
        const send = (await page.getByTestId('chat-send').boundingBox())!;
        expect(send.x + send.width).toBeLessThanOrEqual(field.x + field.width + 1);
      };

      await page.goto('/', { waitUntil: 'domcontentloaded' });
      await setTheme(page, theme);
      await page.getByTestId('orch-side-sheet-toggle').click();
      await expect(page.getByTestId('orch-chat-ask-with-opinion')).toBeVisible();
      await page.getByTestId('orch-chat-second-opinion').click();
      await expect(page.getByTestId('orch-chat-opinion-estimate'))
        .toHaveText('Starts 1 member turn, or 2 if the verdicts differ. Estimated cost: $0.04 to $0.08.');
      expect(started).toBeNull();
      await footerFits();
      await capture('confirm');
      await page.getByTestId('orch-chat-opinion-start').click();
      await expect.poll(() => started).toEqual({ turnId: 'a1' });

      const conversation = page.getByTestId('orchestrator-conversation');
      const shown = conversation.getByTestId('opinion-group');
      await expect(shown).toHaveCount(1);
      await expect(shown.getByTestId('opinion-group-outcome')).toContainText('Dissent');
      await expect(shown.getByTestId('opinion-column')).toHaveCount(2);
      await expect(shown.getByTestId('opinion-blind')).toHaveCount(1);
      await expect(shown.getByTestId('opinion-decision')).toContainText('Casey');
      await expect(conversation.getByText('GIVER-ONLY-IN-GROUP')).toHaveCount(0);
      await expect(conversation.getByText('DECIDER-ONLY-IN-GROUP')).toHaveCount(0);
      const exchange = page.getByTestId('orch-chat-opinion-DEC-DF-7');
      await expect(exchange).toContainText('The verdicts differ · 3 member turns');
      await expect(exchange.getByRole('link')).toHaveAttribute('href', '#/decisions/DEC-DF-7');
      expect(await conversation.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      // DR-1: the library's coloured left bar does not show in Studio.
      const edges = await shown.evaluate(element => {
        const box = element.matches('.opinion') ? element : element.querySelector('.opinion')!;
        const style = getComputedStyle(box);
        return [style.borderLeftWidth, style.borderRightWidth];
      });
      expect(edges[0]).toBe(edges[1]);
      await capture('group');

      await page.getByTestId('orch-chat-opinion-override').click();
      await page.getByTestId('orch-chat-opinion-choice').selectOption('yes');
      await page.getByTestId('orch-chat-opinion-reason').fill('The pilot customer needs it now and imports small files.');
      await capture('override-form');
      await page.getByTestId('orch-chat-opinion-override-save').click();
      await expect.poll(() => override).toEqual({
        expectedSteps: 6, choice: 'yes', reason: 'The pilot customer needs it now and imports small files.',
      });
      await expect(shown.getByTestId('opinion-decision-text')).toContainText('Overridden by the owner · lesson recorded');
      await shown.getByTestId('opinion-decision').scrollIntoViewIfNeeded();
      await capture('overridden');
      if (width > 1000) {
        // The sheet can be dragged down to 360 px on a wide screen too.
        await page.evaluate(key => localStorage.setItem(key, '360'), PANEL_WIDTH_KEY);
        await page.reload({ waitUntil: 'domcontentloaded' });
        await expect(async () => {
          if (!await page.getByTestId('orch-chat-ask-with-opinion').isVisible()) await page.getByTestId('orch-side-sheet-toggle').click();
          await expect(page.getByTestId('orch-chat-ask-with-opinion')).toBeVisible({ timeout: 5_000 });
        }).toPass();
        await expect.poll(async () => Math.round((await sheet.boundingBox())!.width)).toBe(360);
        await footerFits();
        // The decision id stays on one line.
        expect(await exchange.getByRole('link').evaluate(link => link.getClientRects().length)).toBe(1);
        await capture('narrow-sheet');
      }
      expect(errors).toEqual([]);
    });
  }
}
