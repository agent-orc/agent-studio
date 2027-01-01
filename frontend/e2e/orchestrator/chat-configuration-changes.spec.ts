import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { expect, test } from '@playwright/test';
import { setTheme } from '../helpers/theme';

const edits = [
  { id: 'goal-edit', kind: 'goal.set', objectKind: 'goal', object: 'alpha:ALPHA-G1',
    effect: 'Updates the release readiness goal.', args: { changes: { title: 'Release with zero open blockers' } } },
  { id: 'model-edit', kind: 'member.model.set', objectKind: 'team-member', object: 'reviewer-1',
    effect: 'Sets @release-reviewer to Frontier.', args: {} },
  { id: 'rule-edit', kind: 'agent-rule.set', objectKind: 'rule', object: 'workspaces/ws/projects/alpha/rules/release.md',
    effect: 'Updates the release review rule.', args: { markdown: 'Record the passing smoke test in the release checklist.' } },
  { id: 'team-edit', kind: 'team.edit', objectKind: 'team', object: 'ws:alpha',
    effect: '@docs-agt can then propose dossier.document in project Agent Studio (owner-only).', args: {} },
  { id: 'blocked-edit', kind: 'team.edit', objectKind: 'team', object: 'ws:alpha',
    effect: 'Grants @docs-agt the team editor right.', args: {} },
];

for (const theme of ['light', 'dark'] as const) {
  for (const width of [1440, 390]) {
    test(`reviews configuration edits at ${width}px in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      const requested = new Set<string>();
      const saved = new Map<string, string>();
      let release = () => {};
      const previews = new Promise<void>(resolvePreviews => { release = resolvePreviews; });
      const at = '2026-12-15T10:00:00Z';
      const proposals = edits.map(edit => ({
        id: edit.id, kind: edit.kind, args: edit.args, origin: 'directive', contextKey: 'project:demo',
        project: 'demo', turnId: 'reply-1', createdAt: at, effect: edit.effect, rationale: '',
        status: 'proposed', requiresApproval: true, undoable: false,
        impactPreview: { kind: edit.objectKind, id: edit.object, chatProposalId: edit.id },
      }));
      await page.route('**/api/changes/preview', async route => {
        const { id, kind, chatProposalId } = route.request().postDataJSON();
        requested.add(chatProposalId);
        await previews;
        const blocked = chatProposalId === 'blocked-edit';
        await route.fulfill({ json: {
          id: 'preview-' + chatProposalId, kind, objectId: id, atUtc: at, action: 'edit', blocked,
          usedBy: [{ kind: 'team-member', id: 'reviewer-1', label: 'Release reviewer' }],
          unheldRelations: [],
          openCards: [{ project: 'alpha', key: 'ALPHA-10', title: 'Stage the release', state: '4-review', reason: 'claimed' }],
          runningDecisions: [{ id: 'DEC-10', question: 'Is the release ready?', atUtc: at }],
          weeklyCost: { beforeUsd: 2, afterUsd: 3, basis: 'allowance' },
          violations: blocked ? [{ code: 'team-top-required', message: 'Only the team top can hold a team hiring or editing grant.', memberIds: [] }] : [],
        } });
      });
      await page.route('**/api/runner/**/orchestrator-chat/proposals/*/approve', async route => {
        const id = route.request().url().split('/').at(-2)!;
        saved.set(id, route.request().headers()['x-change-preview']);
        await route.fulfill({ json: { proposal: { ...proposals.find(item => item.id === id), status: 'executed' } } });
      });
      await page.route('**/api/runner/**/orchestrator-chat', route => route.fulfill({ json: {
        turns: [{
          id: 'reply-1', ts: at, role: 'orchestrator', text: 'I reviewed the release configuration.',
          proposals: proposals.map(item => saved.has(item.id) ? { ...item, status: 'executed' } : item),
        }],
      } }));
      await page.goto('/', { waitUntil: 'domcontentloaded' });
      await setTheme(page, theme);
      await page.getByTestId('orch-side-sheet-toggle').click();
      const actions = page.getByRole('region', { name: 'Proposed actions' });
      await expect.poll(() => requested.size).toBe(edits.length);
      await expect(actions.getByRole('button', { name: 'Approve' })).toHaveCount(0);
      release();
      const blocked = actions.getByTestId('orch-chat-proposal-blocked-edit');
      await expect(blocked.getByRole('button', { name: 'Approve' })).toBeDisabled();
      await expect(blocked.getByRole('alert')).toContainText('Only the team top');
      const team = actions.getByTestId('orch-chat-proposal-team-edit');
      await expect(team.getByTestId('change-used-by')).toContainText('Release reviewer');
      await expect(team.getByTestId('change-unheld')).toContainText('None.');
      await expect(team.getByTestId('change-cards')).toContainText('ALPHA-10');
      await expect(team.getByTestId('change-decisions')).toContainText('Is the release ready?');
      await expect(team.getByTestId('change-weekly-cost')).toContainText('$3.00');

      const results = process.env.JOB_RESULTS_DIR ?? test.info().outputDir;
      mkdirSync(results, { recursive: true });
      await team.screenshot({ path: resolve(results, `chat-change-${width}-${theme}.png`) });
      await blocked.screenshot({ path: resolve(results, `chat-change-blocked-${width}-${theme}.png`) });
      for (const edit of edits.slice(0, -1)) {
        const proposal = actions.getByTestId('orch-chat-proposal-' + edit.id);
        await proposal.getByRole('button', { name: 'Approve' }).click();
        await expect(proposal).toHaveAttribute('data-status', 'executed');
        expect(saved.get(edit.id)).toBe('preview-' + edit.id);
      }
      expect(saved.has('blocked-edit')).toBe(false);
      await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
    });
  }
}

test('grant and revoke propose a team edit from the composer without starting a model turn', async ({ page }) => {
  const commands: string[] = [];
  let modelTurns = 0;
  let proposal: Record<string, unknown> | null = null;
  await page.route('**/api/runner/**/orchestrator-chat/turns', route => {
    modelTurns++;
    return route.fulfill({ status: 500 });
  });
  await page.route('**/api/runner/**/orchestrator-chat/actions', route => {
    const body = route.request().postDataJSON();
    expect(body.kind).toBe('team.edit');
    const command: string = body.args.command;
    commands.push(command);
    proposal = {
      id: 'directive-' + commands.length, kind: 'team.edit', args: {}, origin: 'directive', contextKey: 'project:demo',
      project: 'demo', turnId: 'reply-1', createdAt: '2026-12-15T10:00:00Z',
      effect: command.startsWith('/grant') ? 'Grant the Dossier right.' : 'Withdraw the Dossier right.',
      status: 'proposed', requiresApproval: true, undoable: false,
      impactPreview: { kind: 'team', id: 'ws:demo', chatProposalId: 'directive-' + commands.length },
    };
    return route.fulfill({ json: { proposal } });
  });
  await page.route('**/api/runner/**/orchestrator-chat', route => route.fulfill({ json: {
    turns: proposal ? [{
      id: 'reply-1', ts: '2026-12-15T10:00:00Z', role: 'orchestrator', text: '', proposals: [proposal],
    }] : [],
    executionReadiness: { ready: true },
  } }));
  await page.route('**/api/changes/preview', route => route.fulfill({ json: { id: 'rights-preview', blocked: false } }));
  await page.goto('/', { waitUntil: 'domcontentloaded' });
  await page.getByTestId('orch-side-sheet-toggle').click();
  const composer = page.getByTestId('chat-input');
  for (const [command, effect] of [
    ['/grant @docs-agt dossier.set owner-only', 'Grant the Dossier right.'],
    ['/revoke @docs-agt dossier.set', 'Withdraw the Dossier right.'],
  ]) {
    await composer.fill(command);
    await page.getByTestId('chat-send').click();
    await expect(page.getByTestId('orch-chat-proposal-effect')).toHaveText(effect);
  }
  expect(commands).toEqual(['/grant @docs-agt dossier.set owner-only', '/revoke @docs-agt dossier.set']);
  expect(modelTurns).toBe(0);
});
