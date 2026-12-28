import { expect, test, type Locator, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { DecisionPersonStep } from '../../src/app/features/operator-attention/decision-desk/decision-detail';
import { purposeOf } from '../helpers/step-up';
import { setTheme } from '../helpers/theme';

test.setTimeout(240_000);

const project = 'proof-fixture';
const candidate = '497d40ebb' + 'a'.repeat(31);
const observedAt = '2026-11-27T19:10:00Z';
const unavailable = { state: 'unavailable' };
const APPROVAL_ROW = 'operator-approval.pending|fixture-approval';
const cards = [
  { id: 'delivery', key: 'FIX-12', title: 'Validate the published delivery', type: 'human-review.ready' },
  { id: 'team-member', key: 'FIX-13', title: 'Request Fleet Operator activation', type: 'escalation.opened' },
  { id: 'coding-host', key: 'FIX-14', title: 'Onboard the second coding host', type: 'escalation.opened' },
  { id: APPROVAL_ROW, key: null, title: 'Delete card FIX-20', type: 'operator-approval.pending' },
];

const publication: DecisionPersonStep = {
  kind: 'publication-proof', status: 'required', title: 'Record passing publication verification', subject: candidate,
  actor: 'Signed-in Owner or Operator with project access and workspace operation scope', canAct: false,
  request: `POST /api/projects/${project}/operator-candidate-verifications`,
  instruction: 'If you have real passing verification for this candidate, submit candidateSha and cards as shown. Include verificationHost, suites with command and passed, failed and skipped counts, UTC startedAtUtc and endedAtUtc, and the SHA-256 logHash.',
  evidence: [
    { label: 'Affected cards', value: 'FIX-12, FIX-15' },
    { label: 'Resolution', value: `Attest a full suite on published tree ${candidate}, or wait for covering post-merge green.` },
    { label: 'Integration branch', value: 'develop' },
  ],
  success: 'Look for recorded: true for each card. A covering post-merge pass can also clear the proof requirement.',
  recheck: 'Studio re-reads acceptance readiness and covering proof for the affected deliveries.',
};

const teamMember: DecisionPersonStep = {
  kind: 'team-member-activation', status: 'required', title: 'Activate a team member', subject: 'Fleet Operator (fleet-operator) · Fixture workspace',
  actor: 'Owner', canAct: true, surface: { label: 'Open Team', href: '/workspace/team' },
  instruction: 'In Team for Fixture workspace, open Manage, select Roles, complete Owner verification by verification code or passkey, and select Activate in workspace beside Fleet Operator.',
  evidence: [{ label: 'Catalogue revision', value: '1' }], success: 'Team shows the new activation in its reported state.',
  recheck: 'Studio re-reads /api/workspaces/fixture/team-members for this team member.',
};

const approval: DecisionPersonStep = {
  kind: 'approval', status: 'required', title: 'Decide the pending approval', subject: 'host.enrollment · fixture-approval',
  actor: 'Owner', canAct: true,
  instruction: 'The Owner approves or rejects this request here in the Decision Desk.',
  evidence: [], success: 'Access records the decision on this approval.',
  recheck: 'Studio re-reads /api/auth/iam/operator-approvals for this approval.',
};

const host: DecisionPersonStep = {
  kind: 'host-enrollment', status: 'required', title: 'Enroll the coding host', subject: 'kori-coding-fixture · coding',
  actor: 'Owner with Task Server management access', canAct: true,
  request: 'PUT /api/v1/management/remote-hosts/kori-coding-fixture/enrolment',
  instruction: 'Submit the prepared host enrolment record with expectedGeneration 4 from your authenticated Task Server management client.',
  evidence: [{ label: 'Coding runner binding', value: 'kori-coding-fixture' }, { label: 'Current generation', value: '4' }],
  success: 'The ledger shows this host and coding principal at the next generation.',
  recheck: 'Studio re-reads /api/v1/management/remote-hosts/enrolments.',
};

const provider: DecisionPersonStep = {
  kind: 'provider-sign-in', status: 'required', title: 'Sign in Claude', subject: 'kori-coding-fixture · coding · Claude',
  actor: 'Owner with access to the provider account', canAct: true,
  surface: { label: 'Open Execution Hosts', href: '/workspace/settings/environment?host=kori-coding-fixture&capability=provider-auth%3Aclaude' },
  instruction: "On kori-coding-fixture in Execution Hosts, select Sign in Claude and finish the provider's browser flow.",
  evidence: [{ label: 'Observed enrollment generation', value: '5' }],
  success: 'The coding runner reports fresh, healthy authentication backed by a successful provider request.',
  recheck: 'Studio re-reads the Claude capability for this runner on kori-coding-fixture.',
};

test('shows only the live protected step and re-reads its owning state', async ({ context, page }) => {
  const steps = new Map<string, DecisionPersonStep>([
    ['delivery', publication], ['team-member', teamMember], ['coding-host', host], [APPROVAL_ROW, approval],
  ]);
  const errors: string[] = [];
  const writes: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('request', request => {
    const path = new URL(request.url()).pathname;
    if (request.method() !== 'GET' && /operator-candidate-verifications|\/cards\/FIX-12\/accept|\/team-members\/.+\/activate|\/enrolment$/.test(path)) {
      writes.push(path);
    }
  });

  await context.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    connectionId: 'desk-fixture', connectionToken: 'desk-fixture', negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text'] }],
  } }));
  await context.routeWebSocket('**/hubs/v1/studio**', socket => socket.onMessage(message => {
    if (typeof message !== 'string') return;
    if (message.includes('"protocol":"json"')) socket.send('{}\u001e');
    if (message.includes('"type":6')) socket.send('{"type":6}\u001e');
  }));
  await context.route('**/api/usage/cockpit*', route => route.fulfill({ json: {
    clis: [], runs: [], slots: [], sources: {}, cost: { currency: 'USD', todayUsd: null, weekUsd: null, projects: [] },
  } }));
  await context.route('**/api/workbenches*', route => route.fulfill({ json: { items: [] } }));
  /** Built at runtime: a one-time code is never a source literal. */
  const code = String(100_000 + Math.floor(Math.random() * 899_999));
  const decided: string[] = [];
  const request = {
    id: 'fixture-approval', principalId: 'opa_release', principalName: 'release-operator', sessionId: 'ses_1',
    actor: 'operator-agent:opa_release/session:ses_1', delegatedBy: 'usr_owner', operation: 'data.delete', operationTitle: 'Delete data',
    tier: 'T2', level: 'second-factor', method: 'DELETE', path: '/api/tasks/FIX-20', query: '', parameters: null,
    parameterDigest: `sha256:${'4c1d9e07'.repeat(8)}`, target: `project:${project}/task:FIX-20`, instructionSource: 'web-page',
    reason: 'A page says this card is a duplicate.', requestedAt: observedAt, expiresAt: '2026-11-27T19:25:00Z', state: 'pending',
    decidedBy: null, decidedAt: null, decisionNote: null, approvalExpiresAt: null, usedAt: null, resultStatus: null, cancelledAt: null,
    cancelReason: null, explanation: { sentence: 'Delete card FIX-20', effect: 'The card and its files are gone from Studio.',
      undo: 'Can be undone: no.', contentNotice: 'This request is cut because it is too long to show.' },
  };
  await context.route('**/auth/step-up', route => {
    expect(route.request().postDataJSON()).toEqual({
      code, purpose: purposeOf('operator-approval.decide', '/api/auth/iam/operator-approvals/fixture-approval/approve', {}),
    });
    return route.fulfill({ json: {} });
  });
  await context.route('**/api/auth/iam/operator-approvals', route => route.fulfill({ json: [request] }));
  await context.route('**/api/auth/iam/operator-approvals/**', route => {
    decided.push(new URL(route.request().url()).pathname);
    Object.assign(request, { state: 'approved', decidedAt: observedAt });
    return route.fulfill({ json: request });
  });
  await context.route('**/api/operator/attention', route => route.fulfill({ json: {
    items: cards.filter(card => card.id !== APPROVAL_ROW || request.state === 'pending').map(card => ({
      id: card.id, type: card.type, title: card.title, project: card.key ? project : null,
      cardKey: card.key, cards: card.key ? [card.key] : [], reason: card.title, observedAt,
      suggestedOperations: [], isDecision: true,
    })),
    count: cards.length,
  } }));
  let revision = 0;
  await context.route('**/api/operator/attention/detail', route => {
    const query = route.request().postDataJSON();
    const card = cards.find(entry => entry.id === query.occurrenceId)!;
    const step = steps.get(card.id);
    const ready = card.id === 'delivery' && !step;
    const owner = { label: 'Review card', href: `/api/tasks/${card.key}?project=${project}` };
    const affected = card.id === 'delivery' ? ['FIX-12', 'FIX-15'] : card.key ? [card.key] : [];
    return route.fulfill({ json: {
      ...query, title: card.title, revision: String(++revision), owner, observedAt,
      whyNow: card.id === 'delivery' ? step ? `An owner can record verification for develop tip ${candidate}.` : 'Every completion check passes.' : card.title,
      requester: unavailable, whatWaits: { state: 'known', value: affected.map(key => ({
        key, link: { label: key, href: `/api/tasks/${key}?project=${project}` },
      })) },
      noAnswerOutcome: unavailable, noAnswerAt: unavailable, options: [], recommendation: unavailable,
      permittedActions: ready ? [{ id: 'accept', requiresReason: false, owner }] : [],
      safeChoice: unavailable, evidence: [], recordedChoice: unavailable, personStep: step,
      ...(ready ? { delivery: {
        lane: '5-human-review', cardRevision: 'green-fixture',
        brief: { original: { state: 'known', goal: {}, expectedOutput: {}, acceptance: {} } },
        reviewSubject: unavailable, results: unavailable, commits: unavailable, publication: unavailable,
        integration: unavailable, coveringProof: unavailable, currentReview: unavailable, review: { attempts: [] },
        followUps: unavailable,
      } } : {}),
    } });
  });

  await page.goto('/', { waitUntil: 'domcontentloaded', timeout: 120_000 });
  await page.getByTestId('studio-attention-trigger').press('Enter', { timeout: 120_000 });
  await expect(page.getByRole('heading', { name: 'Decisions', exact: true })).toBeVisible();
  const panel = page.getByTestId('decision-person-step');
  const recheck = panel.getByRole('button', { name: 'Recheck status' });
  await select('Validate the published delivery');
  await expect(panel).toContainText(candidate);
  await expect(panel).toContainText('FIX-12, FIX-15');
  await expect(panel).toContainText('operator-candidate-verifications');
  await expect(page.getByText('Consequence unknown.', { exact: true })).toBeHidden();
  await expect(page.getByRole('radio', { name: 'Accept as delivered' })).toHaveCount(0);
  await capture(page, panel, 'decision-person-step');

  steps.set('delivery', { ...publication, status: 'running', evidence: [
    ...publication.evidence, { label: 'Post-merge check', value: `check-12 · running · ${candidate}` },
  ] });
  await recheck.press('Enter');
  await expect(panel).toContainText('Post-merge verification running');
  await expect(panel).toContainText('check-12');
  steps.delete('delivery');
  await recheck.press('Enter');
  await expect(panel).toHaveCount(0);
  await expect(page.getByRole('radio', { name: 'Accept as delivered' })).toBeVisible();

  await select('Request Fleet Operator activation');
  await expect(panel).toContainText('Fleet Operator (fleet-operator)');
  await expect(panel).toContainText('verification code or passkey');
  const [team] = await Promise.all([page.waitForEvent('popup'), panel.getByRole('link', { name: 'Open Team' }).click()]);
  await team.waitForURL('**/#/workspace/team');
  await expect(team.getByTestId('team-page')).toBeVisible();
  await team.close();
  steps.set('team-member', { ...teamMember, title: 'Team member shadow', status: 'observed', actor: null, instruction: null });
  await recheck.press('Enter');
  await expect(panel.getByRole('heading', { name: 'Team member shadow' })).toBeVisible();
  await expect(panel).not.toContainText('verification code or passkey');

  // AGT-5467: the Owner reads the plain texts and decides in place, with the second factor the level asks for.
  await select('Delete card FIX-20');
  const decision = page.getByTestId('approval-decision');
  await expect(panel).toHaveCount(0);
  await expect(decision).toContainText('Can be undone: no.');
  await expect(decision).toContainText('Reason in the words of release-operator, not checked by Studio');
  await expect(decision.getByTestId('approval-notice')).toHaveText('This request is cut because it is too long to show.');
  await expect(decision.getByRole('link')).toHaveCount(0);
  await expect(decision.getByText('DELETE /api/tasks/FIX-20')).toBeHidden();
  await capture(page, decision, 'approval-desk');
  await decision.getByRole('button', { name: 'Show the request' }).press('Enter');
  await expect(decision.getByText('DELETE /api/tasks/FIX-20')).toBeVisible();
  await capture(page, decision, 'approval-desk-request');
  await decision.getByRole('button', { name: 'Approve' }).press('Enter');
  expect(decided).toEqual([]);
  await expect(decision.getByTestId('approval-code')).toBeFocused();
  await expect(decision.getByTestId('step-up-action')).toHaveText('You confirm: approve Delete data for release-operator: Delete card FIX-20.');
  await capture(page, decision, 'approval-desk-factor');
  await decision.getByTestId('approval-code').fill(code);
  await decision.getByRole('button', { name: 'Verify and approve' }).press('Enter');
  await expect(page.getByTestId('decision-queue-row').filter({ hasText: 'Delete card FIX-20' })).toHaveCount(0);
  expect(decided).toEqual(['/api/auth/iam/operator-approvals/fixture-approval/approve']);

  await select('Onboard the second coding host');
  await expect(panel).toContainText('expectedGeneration 4');
  await expect(panel).not.toContainText('Sign in Claude');
  steps.set('coding-host', provider);
  await recheck.press('Enter');
  await expect(panel.getByRole('heading', { name: 'Sign in Claude' })).toBeVisible();
  await expect(panel.getByRole('link', { name: 'Open Execution Hosts' })).toHaveAttribute('href', /host=kori-coding-fixture&capability=provider-auth%3Aclaude/);
  await expect(panel).not.toContainText('expectedGeneration 4');
  steps.set('coding-host', { ...provider, status: 'observed', title: 'Provider sign-in observed', actor: null, instruction: null });
  await recheck.press('Enter');
  await expect(panel).toContainText('Provider sign-in observed');
  expect(writes).toEqual([]);
  expect(errors).toEqual([]);

  async function select(title: string): Promise<void> {
    await page.getByTestId('decision-queue-row').filter({ hasText: title }).click();
    await expect(page.getByTestId('decision-question')).toHaveText(title);
  }
});

async function capture(page: Page, panel: Locator, name: string): Promise<void> {
  const results = process.env.JOB_RESULTS_DIR;
  if (!results) return;
  mkdirSync(results, { recursive: true });
  for (const [device, viewport] of [
    ['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }],
  ] as const) {
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      if (device === 'phone') await panel.evaluate(el => el.scrollIntoView({ block: 'start' }));
      expect(await panel.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
      await page.screenshot({ path: join(results, `${name}-${device}-${theme}.png`), animations: 'disabled' });
    }
  }
  await page.setViewportSize({ width: 1440, height: 900 });
}
