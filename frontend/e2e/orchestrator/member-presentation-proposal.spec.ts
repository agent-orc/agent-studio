import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Locator, type Page } from '@playwright/test';
import { common, openDesk } from '../fixtures/decision-desk';
import { toggleProjectChat } from '../helpers/studio-nav';
import { setTheme } from '../helpers/theme';

const at = '2026-12-28T10:00:00Z';
const record = 'DEC-AGT-80';
const reason = 'The Owner asked for details three times this week, on 22, 24 and 27 December.';
const effect = '@quinn asks to change how it writes and presents itself.';
const args = { member: 'prs_quinn', changes: [
  { field: 'tone.length', label: 'Length', before: '20 (brief)', after: '80 (detailed)' },
  { field: 'habit', label: 'Habit', before: null, after: 'Names the source of every number.' },
  { field: 'answerLength.chat', label: 'Answers in the chat', before: 'Short', after: 'Full' },
  { field: 'voice', label: 'Style text', before: 'Tone: brief.', after: 'Tone: detailed. Habit: Names the source of every number.' },
] };
const proposal = {
  id: 'reply-1', kind: 'member.presentation.set', args, origin: 'model', contextKey: 'project:demo', project: 'demo',
  turnId: 'reply-1', createdAt: at, effect, rationale: reason, status: 'proposed', requiresApproval: true, undoable: false,
  decisionId: record, impactPreview: { kind: 'team', id: 'ws:demo', chatProposalId: 'reply-1' },
};

/** The server of one open proposal; `decisions` lists what the page sent. */
async function serve(page: Page, conflict = false) {
  const decisions: string[] = [];
  let status = 'proposed';
  const failure = 'The team file changed after this proposal, so nothing was applied. The member can propose the change again.';
  const current = () => ({ ...proposal, status, ...(status === 'failed' ? { error: failure } : {}) });
  await page.route('**/api/changes/preview', route => route.fulfill({ json: {
    id: 'preview-1', kind: 'team', objectId: 'ws:demo', atUtc: at, action: 'publish', blocked: false,
    usedBy: [{ kind: 'team-member', id: 'prs_quinn', label: 'Quinn', detail: 'Quality lead' }],
    unheldRelations: [], openCards: [], runningDecisions: [], violations: [], weeklyCost: { beforeUsd: 3, afterUsd: 3, basis: 'team' },
  } }));
  await page.route('**/api/runner/**/orchestrator-chat/proposals/*/*', route => {
    const choice = route.request().url().split('/').at(-1)!;
    decisions.push(`${choice} ${route.request().headers()['x-change-preview'] ?? '-'}`);
    status = choice === 'reject' ? 'rejected' : conflict ? 'failed' : 'executed';
    return route.fulfill(conflict ? { status: 409, json: { code: 'team-version-changed', error: failure, proposal: current() } }
      : { json: { proposal: current() } });
  });
  await page.route('**/api/runner/**/orchestrator-chat', route => route.fulfill({ json: { turns: [{
    id: 'reply-1', ts: at, role: 'orchestrator', text: 'I would like to answer in more detail from now on.', proposals: [current()],
  }] } }));
  const url = '**/api/decision-records/' + record;
  await page.route('**/api/decision-records/team-changes', route => route.fulfill({ json: status !== 'proposed' ? [] : [
    { id: record, question: effect, kind: 'team-chat-proposal', pinned: true, status: 'open', addresseeKind: 'owner' },
  ] }));
  await page.route(url + '/chat-proposal', route => route.fulfill({ json: current() }));
  await page.route(url, route => {
    const open = status === 'proposed';
    const proposed = { atUtc: at, kind: 'team-chat-proposal', status: 'open', choice: null, reasons: reason,
      chatProposal: { kind: proposal.kind, args }, deciders: [{ kind: 'team-member', identity: 'prs_quinn', verdict: 'proposed', atUtc: at, shadow: false }] };
    return route.fulfill({ json: {
      id: record, project: 'PROJ-1', question: effect, status: open ? 'open' : 'decided', choice: open ? null : 'reject', reasons: reason,
      options: [{ id: 'approve', label: 'Approve' }, { id: 'reject', label: 'Reject' }], deciders: [], versions: [],
      timeline: open ? [proposed] : [proposed, { atUtc: at, kind: 'chat-proposal-reject', status: 'decided', choice: 'reject', deciders: [] }],
    } });
  });
  await page.route(url + '/context', route => route.fulfill({ json: { canOverride: true, workspace: 'ws', articles: [] } }));
  await page.route(url + '/cost', route => route.fulfill({ status: 503 }));
  return decisions;
}

async function expectValues(block: Locator) {
  const habit = block.locator('[data-field="habit"]');
  await expect(habit).toContainText('Not set');
  await expect(habit).toContainText('Names the source of every number.');
  const length = block.locator('[data-field="answerLength.chat"] td');
  await expect(length).toHaveText(['Short', 'Full']);
  await expect(block).toContainText(reason);
}

async function capture(target: Locator, name: string) {
  const directory = join(process.env.JOB_RESULTS_DIR ?? test.info().outputDir, 'member-presentation');
  mkdirSync(directory, { recursive: true });
  // Nothing may stand beside the block: long texts wrap.
  expect(await target.evaluate(element => element.scrollWidth <= element.clientWidth + 1)).toBe(true);
  await target.screenshot({ path: join(directory, name + '.png') });
}

for (const theme of ['light', 'dark'] as const) {
  for (const width of [1440, 390]) {
    test(`the chat shows old and new value and saves only after Approve at ${width}px in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      const decisions = await serve(page);
      await page.goto('/', { waitUntil: 'domcontentloaded' });
      await setTheme(page, theme);
      await toggleProjectChat(page);
      const block = page.getByTestId('orch-chat-proposal-reply-1');
      await expectValues(block);
      const approve = block.getByRole('button', { name: 'Approve' });
      await expect(approve).toBeEnabled();
      expect(decisions).toEqual([]);
      await capture(block, `chat-${width}-${theme}`);
      await approve.click();
      await expect(block).toHaveAttribute('data-status', 'executed');
      expect(decisions).toEqual(['approve preview-1']);
      await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
    });

    test(`the open decisions show the same block at ${width}px in ${theme}`, async ({ context, page }) => {
      await page.setViewportSize({ width, height: 900 });
      await common(context);
      const decisions = await serve(page);
      await openDesk(page, '/#/decision-desk');
      await setTheme(page, theme);
      const list = page.getByRole('region', { name: 'Pinned team decisions' });
      await expect(list.getByText('Member proposal', { exact: true })).toBeVisible();
      await expectValues(list);
      await expect(list.getByRole('button', { name: 'Approve' })).toBeEnabled();
      await capture(list, `open-decisions-${width}-${theme}`);

      await list.getByRole('link', { name: effect }).click();
      const detail = page.getByRole('region', { name: 'Proposed look and voice' });
      await expectValues(detail);
      await expect(detail.getByRole('button', { name: 'Approve' })).toBeEnabled();
      await capture(detail, `decision-${width}-${theme}`);
      await detail.getByRole('button', { name: 'Reject' }).click();
      await expect(detail.getByRole('button')).toHaveCount(0);
      expect(decisions).toEqual(['reject -']);
    });
  }
}

test('a team that changed in the meantime applies nothing and says so', async ({ page }) => {
  await serve(page, true);
  await page.goto('/', { waitUntil: 'domcontentloaded' });
  await toggleProjectChat(page);
  const block = page.getByTestId('orch-chat-proposal-reply-1');
  await block.getByRole('button', { name: 'Approve' }).click();
  await expect(block.getByRole('alert')).toContainText('nothing was applied');
  await expect(block.getByRole('button', { name: 'Approve' })).toHaveCount(0);
});
