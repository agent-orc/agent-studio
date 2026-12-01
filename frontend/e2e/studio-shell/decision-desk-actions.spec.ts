import { expect, test, type BrowserContext, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';

test.setTimeout(240_000);

const NOW = '2026-11-28T11:00:00Z';
const PROJECT = 'release-control';
const CARD = 'REL-12';
const DELIVERY = 'review-rel-12';
const NATIVE = 'native-rel-12';
const DOSSIER = 'publication-checklist';
const POINT = 'verification';
const REASON = 'The current manifest matches the published evidence.';
const INSTRUCTION = 'Re-run the manifest check and attach the release SHA to the report.';
const TIMELINE = '/api/tasks/REL-12/timeline?project=release-control';
const EVIDENCE = { label: 'Review evidence', href: '/api/tasks/REL-12/results/review.md?project=release-control' };
const UNAVAILABLE = { state: 'unavailable' };
const known = <T>(value: T) => ({ state: 'known', value });
const IDS = ['require-proof', 'waive-proof', 'dual-review', 'gate-check', 'keep-checklist'];
const receiptPath = (id: string) => `/api/operator/attention/${PROJECT}/receipts/${id}`;
const dateFields = { observedAt: NOW, requester: known('Release coordinator'), noAnswerAt: UNAVAILABLE };
const action = (id: string) => ({ id, requiresReason: true, owner: EVIDENCE });

async function openDesk(page: Page, path = '/') {
  await page.goto(path, { waitUntil: 'domcontentloaded', timeout: 120_000 });
  if (path === '/') {
    const trigger = page.getByTestId('studio-attention-trigger');
    await expect(trigger).toBeVisible({ timeout: 120_000 });
    await trigger.press('Enter');
  }
  await expect(page.getByRole('heading', { name: 'Decision Desk' })).toBeVisible({ timeout: 30_000 });
}

async function common(context: BrowserContext, item?: object, dossierOpen?: () => boolean) {
  await context.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    connectionId: 'decision-desk', connectionToken: 'decision-desk', negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text'] }],
  } }));
  await context.routeWebSocket('**/hubs/v1/studio**', socket => socket.onMessage(message => {
    if (typeof message !== 'string') return;
    if (message.includes('"protocol":"json"')) socket.send('{}\u001e');
    if (message.includes('"type":6')) socket.send('{"type":6}\u001e');
  }));
  await context.route('**/api/operator/attention', route => route.fulfill({
    json: { items: item ? [item] : [], count: item ? 1 : 0 },
  }));
  await context.route('**/api/workbenches', route => route.fulfill({ json: { items: dossierOpen?.() ? [{
    projectName: PROJECT,
    workbench: { id: DOSSIER, title: 'Publication checklist', status: 'decision-pending', openDecisionCount: 1, updatedAtUtc: NOW },
  }] : [] } }));
  await context.route('**/api/operator/backups', route => route.fulfill({ json: {
    state: 'ok', stale: false, generatedAt: NOW, warnings: [], backups: [], offHost: {},
  } }));
  await context.route('**/api/v1/management/credential-inventory', route =>
    route.fulfill({ json: { generatedAt: NOW, items: [] } }));
}

function attention(id: string, type: string, title: string) {
  return { id, type, title, project: PROJECT, cardKey: CARD, cards: [CARD], reason: title,
    observedAt: NOW, suggestedOperations: [], isDecision: true };
}

function deliveryDetail(revision: string, actions: string[], sha?: string) {
  const owner = { label: 'Review card', href: '/api/tasks/REL-12?project=release-control' };
  const optionId = actions[0];
  return {
    ...dateFields, occurrenceId: DELIVERY, subjectKind: 'card', subjectKey: CARD, project: PROJECT,
    title: 'Validate the release manifest', revision, owner, whyNow: 'Human Review is waiting on a delivery decision.',
    whatWaits: known([{ key: CARD, link: owner }]),
    noAnswerOutcome: known('The card remains in Human Review.'),
    options: [], safeChoice: UNAVAILABLE, permittedActions: actions.map(action),
    recommendation: known({ optionId, reason: known(REASON), provenance: EVIDENCE }),
    recordedChoice: UNAVAILABLE, evidence: [EVIDENCE],
    delivery: {
      lane: '5-human-review', cardRevision: 'card-' + revision,
      brief: { original: { state: 'known', goal: { sentence: 'Validate the release manifest.', source: EVIDENCE },
        expectedOutput: { sentence: 'Deliver the rollback report.' },
        acceptance: { sentence: 'Match proof to the release commit.' } } },
      reviewSubject: known({ resultSha: 'b'.repeat(40), runAttemptId: 'release-run' }),
      results: known([{ path: 'review.md', sizeBytes: 2183, link: EVIDENCE }]),
      commits: UNAVAILABLE, publication: UNAVAILABLE, integration: UNAVAILABLE, coveringProof: UNAVAILABLE,
      currentReview: UNAVAILABLE, review: { attempts: [] }, followUps: known([]),
      stop: sha ? { code: 'integration-unverified', reason: 'The gate report covers an earlier publication.', uncoveredPublication: sha } : null,
    },
  };
}

async function preview(page: Page, choice: string, reason: string, instruction?: string) {
  await page.getByRole('radio', { name: choice }).press('Space');
  await page.getByRole('textbox', { name: 'Reason', exact: true }).fill(reason);
  if (instruction) await page.getByRole('textbox', { name: 'Instruction for the next round' }).fill(instruction);
  await page.getByRole('button', { name: 'Review decision' }).press('Enter');
  await expect(page.getByRole('heading', { name: 'Confirm decision' })).toBeFocused();
}

async function confirm(page: Page) {
  await page.getByTestId('decision-action-confirm').press('Enter');
}

for (const kind of ['accept', 'send-back'] as const) {
  test(`delivery desk records ${kind}, shows the owner effect and reopens the receipt`, async ({ page, context, browser }) => {
    const label = kind === 'accept' ? 'Accept as delivered' : 'Send back for another round';
    const queued = kind === 'send-back';
    const item = attention(DELIVERY, 'human-review.ready', 'Validate the release manifest');
    let writes = 0;
    const id = (queued ? 'd' : 'a').repeat(64);
    const reason = queued ? 'The report should name the exact release SHA.' : 'The revised report matches the manifest.';
    const receipt = {
      id, status: 'applied', actor: 'human:release-owner', recordedAtUtc: NOW, timeline: TIMELINE, evidence: [EVIDENCE],
      intent: { project: PROJECT, subjectKey: CARD, occurrenceId: DELIVERY, action: kind, reason,
        instruction: queued ? INSTRUCTION : null },
      effect: queued ? { lane: '2-ready', followUp: 'queued', nextRoundId: id } : { lane: '6-completed' },
    };
    await common(context, item);
    await context.route('**/api/operator/attention/detail', route => route.fulfill({
      json: deliveryDetail('rev-1', [kind]),
    }));
    await context.route(`**/api/operator/attention/${PROJECT}/cards/${CARD}/${kind}`, route => {
      writes++;
      const request = route.request();
      expect(request.headers()['if-match']).toBe('card-rev-1');
      expect(request.postDataJSON()).toEqual({
        occurrenceId: DELIVERY, revision: 'rev-1', reason, idempotencyKey: expect.any(String),
        ...(queued ? { instruction: INSTRUCTION } : {}),
      });
      return route.fulfill({ json: receipt });
    });
    await openDesk(page);
    await page.getByRole('radio', { name: label }).press('Space');
    await expect(page.getByRole('textbox', { name: 'Reason', exact: true })).toHaveValue(REASON);
    await preview(page, label, reason, queued ? INSTRUCTION : undefined);
    await page.getByRole('button', { name: 'Cancel preview' }).press('Enter');
    expect(writes).toBe(0);
    await expect(page.getByRole('button', { name: 'Review decision' })).toBeFocused();
    await page.getByRole('button', { name: 'Review decision' }).press('Enter');
    await confirm(page);
    const displayed = page.getByTestId('decision-action-receipt');
    await expect(displayed).toContainText('Applied');
    await expect(displayed.getByTestId('decision-action-effect')).toHaveText(queued ? 'Next round queued · Ready' : 'Accepted');
    await expect(displayed).toContainText(reason);
    await expect(displayed).toContainText('human:release-owner');
    await expect(displayed.getByRole('link', { name: 'Review evidence' })).toHaveAttribute('href', EVIDENCE.href);
    if (queued) await expect(displayed).toContainText(INSTRUCTION);
    expect(writes).toBe(1);

    const reopenedContext = await browser.newContext();
    try {
      await common(reopenedContext);
      await reopenedContext.route('**' + receiptPath(id), route => route.fulfill({ json: receipt }));
      const path = await displayed.getByRole('link', { name: 'Reopen receipt' }).getAttribute('href');
      await openDesk(await reopenedContext.newPage(), path!);
      const reopened = reopenedContext.pages()[0].getByTestId('decision-action-receipt');
      await expect(reopened).toContainText(reason);
      await expect(reopened.getByRole('link', { name: 'Task timeline' })).toHaveAttribute('href', TIMELINE);
      await expect(reopened.getByRole('link', { name: 'Review evidence' })).toBeVisible();
    } finally {
      await reopenedContext.close();
    }
  });
}

test('exception keeps refusals and owner approval visible, and requires a fresh preview after a revision change', async ({ page, context }) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  const sha = 'c'.repeat(40);
  const item = attention(DELIVERY, 'human-review.ready', 'Validate the release manifest');
  let revision = 'rev-1';
  let writes = 0;
  let approved = false;
  let command: object;
  const reason = 'The manifest exception covers the optional checks only.';
  const receipt = {
    id: 'e'.repeat(64), actor: 'operator:release-agent', recordedAtUtc: NOW, timeline: TIMELINE,
    intent: { project: PROJECT, subjectKey: CARD, occurrenceId: DELIVERY, sourceRevision: 'rev-2', action: 'accept-with-reason', reason },
  };
  const pending = { ...receipt, status: 'pending-approval', approvalId: 'owner-approval' };
  await common(context, item);
  await context.route('**/api/operator/attention/detail', route => route.fulfill({
    json: deliveryDetail(revision, ['accept-with-reason', 'send-back']),
  }));
  await context.route('**' + receiptPath(receipt.id), route => route.fulfill({
    json: { ...pending, approvedBy: approved ? 'human:release-owner' : null },
  }));
  await context.route(`**/api/operator/attention/${PROJECT}/cards/${CARD}/accept-with-reason`, route => {
    writes++;
    const request = route.request();
    const body = request.postDataJSON();
    if (writes === 1) {
      expect(body.revision).toBe('rev-1');
      revision = 'rev-2';
      return route.fulfill({ status: 412, json: { ...receipt, id: 'f'.repeat(64), status: 'refused',
        failure: { error: 'stale-decision-evidence', message: 'This review belongs to an old epoch.' } } });
    }
    expect(body.revision).toBe('rev-2');
    expect(request.headers()['if-match']).toBe('card-rev-2');
    if (writes === 2) {
      command = body;
      return route.fulfill({ status: 202, json: pending });
    }
    expect(body).toEqual(command);
    expect(request.headers()['x-operator-approval']).toBe('owner-approval');
    return route.fulfill({ status: 409, json: { ...receipt, status: 'refused', uncoveredPublication: sha,
      proofRoute: `/api/projects/${PROJECT}/operator-candidate-verifications`,
      failure: { message: 'The latest published integration tip lacks covering proof.' } } });
  });

  await openDesk(page);
  await preview(page, 'Accept with an exception', reason);
  await confirm(page);
  await expect(page.getByText('This review belongs to an old epoch.')).toBeVisible();
  await expect(page.getByTestId('decision-action-confirm')).toHaveCount(0);
  await page.getByRole('button', { name: 'Refresh decision evidence' }).press('Enter');
  await preview(page, 'Accept with an exception', reason);
  if (process.env.JOB_RESULTS_DIR) {
    const dir = process.env.JOB_RESULTS_DIR;
    mkdirSync(dir, { recursive: true });
    for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
      await page.setViewportSize(viewport);
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.getByTestId('decision-action-preview').evaluate(el => el.scrollIntoView({ block: 'center' }));
        expect(await page.getByTestId('studio-main').evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
        await page.screenshot({ path: join(dir, `decision-preview-${viewport.width}-${theme}.png`), animations: 'disabled' });
      }
    }
  }
  await confirm(page);
  await expect(page.getByText('Pending approval', { exact: true })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Open approval' })).toHaveAttribute('href', /approval=owner-approval/);
  await expect(page.getByText('Applied', { exact: true })).toHaveCount(0);
  approved = true;
  await page.getByRole('button', { name: 'Check receipt status' }).press('Enter');
  await page.getByRole('button', { name: 'Submit approved request' }).press('Enter');
  await expect(page.getByText('The latest published integration tip lacks covering proof.')).toBeVisible();
  await expect(page.getByText(sha, { exact: true })).toBeVisible();
  await expect(page.getByTestId('decision-action-receipt')).toContainText('Check the review card for current readiness.');
  await expect(page.getByRole('button', { name: 'Open review card' })).toBeVisible();
  await expect(page.getByText('Applied', { exact: true })).toHaveCount(0);
  expect(writes).toBe(3);
  expect(errors).toEqual([]);
});

test('native apply failure is shown from owning history without upgrading the operator', async ({ page, context }) => {
  const item = attention(NATIVE, 'decision-card.opened', 'Choose a publication policy');
  const owner = { label: 'Decision card', href: `/api/tasks/${CARD}?project=${PROJECT}` };
  let recorded = false;
  let appointed = false;
  let writes = 0;
  await common(context, item);
  await context.route('**/api/operator/attention/detail', route => route.fulfill({ json: {
    ...dateFields, occurrenceId: NATIVE, subjectKind: 'card', subjectKey: CARD, project: PROJECT,
    revision: 'native-revision', cardRevision: 'native-card-revision', requiredDecider: 'role:release-owner',
    title: item.title, owner, whyNow: 'Publication is blocked.', whatWaits: known([]), noAnswerOutcome: UNAVAILABLE,
    options: [{ id: 'require-proof', label: 'Require proof' }, { id: 'waive-proof', label: 'Waive proof' }],
    permittedActions: appointed && !recorded ? [action('decide')] : [], safeChoice: UNAVAILABLE,
    recommendation: UNAVAILABLE, dueState: recorded ? 'decided' : 'pending', evidence: [owner, { label: 'Decision timeline', href: TIMELINE }],
    recordedChoice: recorded ? known({ optionIds: ['require-proof'], actor: 'release-owner', at: NOW,
      reason: known(REASON), effect: 'apply-failed', effectReason: 'REL-18 moved while the decision was being applied.' }) : UNAVAILABLE,
  } }));
  await context.route(url => url.pathname === `/api/tasks/${CARD}/decision`, route => {
    writes++;
    expect(route.request().headers()['if-match']).toBe('native-card-revision');
    expect(route.request().postDataJSON()).toEqual({ optionId: 'require-proof', rationale: REASON });
    recorded = true;
    return route.fulfill({ json: { decision: {
      status: 'decided', chosenOptionId: 'require-proof', rationale: REASON, decidedBy: 'release-owner',
      history: [{ applyOutcome: 'apply-failed' }],
    }, targetState: '6-completed' } });
  });
  await openDesk(page);
  await expect(page.getByRole('button', { name: 'Open decision card' })).toBeVisible();
  await expect(page.getByTestId('decision-action')).toHaveCount(0);
  expect(writes).toBe(0);
  appointed = true;
  await page.getByRole('button', { name: 'Refresh', exact: true }).press('Enter');
  await expect(page.getByText(/Required decider.*release.owner/i)).toBeVisible();
  await preview(page, 'Require proof', REASON);
  await confirm(page);
  await expect(page.getByText('Apply failed', { exact: true })).toBeVisible();
  await expect(page.getByText('REL-18 moved while the decision was being applied.')).toBeVisible();
  await expect(page.getByText('require-proof', { exact: true })).toBeVisible();
  await expect(page.getByText(REASON, { exact: true })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Decision timeline' })).toBeVisible();
  await expect(page.getByText(/^Applied/)).toHaveCount(0);
  expect(writes).toBe(1);
});

test('five-option Dossier keeps multi-select IDs through prepare and confirms only the selected question', async ({ page, context }) => {
  let recorded = false;
  let prepares = 0;
  let confirms = 0;
  const selected = [IDS[0], IDS[4]];
  const fingerprint = 'a'.repeat(64);
  const sourceRevision = 'b'.repeat(40);
  const owner = { label: 'Dossier', href: `/api/projects/${PROJECT}/workbenches/${DOSSIER}` };
  const saved = { decisionId: 'release-window', kind: 'single', selectedOptionIds: ['friday'], comment: 'Use Friday.' };
  const response = { decisionId: POINT, kind: 'multi', selectedOptionIds: selected, comment: REASON };
  let operationId: string;
  await common(context, undefined, () => !recorded);
  await context.route('**/api/operator/attention/detail', route => {
    const query = route.request().postDataJSON();
    return route.fulfill({ json: {
      ...query, ...dateFields, project: PROJECT, title: 'Publication checklist', owner, whyNow: 'Evidence policy is pending.',
      revision: fingerprint, dossierRevision: sourceRevision, dossierFingerprint: fingerprint, dossierResponses: [saved],
      question: 'Which checks should the checklist require?', decisionId: POINT, decisionKind: 'multi',
      whatWaits: known([]), noAnswerOutcome: UNAVAILABLE, safeChoice: UNAVAILABLE,
      options: IDS.map((id, index) => ({ id, label: `Verification option ${index + 1}` })),
      permittedActions: recorded ? [] : [action('decide-in-dossier')], recommendation: UNAVAILABLE,
      dueState: recorded ? 'decided' : 'pending', evidence: [owner],
      recordedChoice: recorded ? known({ optionIds: selected, reason: known(REASON), actor: 'Operator', at: NOW,
        effect: 'recorded' }) : UNAVAILABLE,
    } });
  });
  await context.route(`**/api/projects/${PROJECT}/workbenches/${DOSSIER}/decisions/*`, route => {
    const body = route.request().postDataJSON();
    expect(body).toEqual(expect.objectContaining({
      outcome: 'record-only', expectedRevision: sourceRevision, expectedFingerprint: fingerprint, responses: [saved, response],
    }));
    if (route.request().url().endsWith('/prepare')) {
      prepares++;
      operationId = body.operationId;
      expect(body.confirmed).toBeUndefined();
    } else {
      confirms++;
      expect(body.operationId).toBe(operationId);
      expect(body.confirmed).toBe(true);
      recorded = true;
    }
    return route.fulfill({ json: { success: true, decisionStage: recorded ? 'succeeded' : 'prepared',
      revision: sourceRevision, fingerprint, workbenchId: DOSSIER, operationId, responses: [saved, response] } });
  });
  await openDesk(page);
  await expect(page.getByRole('checkbox', { name: /Verification option/ })).toHaveCount(5);
  await page.getByRole('checkbox', { name: 'Verification option 1' }).press('Space');
  await page.getByRole('checkbox', { name: 'Verification option 5' }).press('Space');
  await page.getByRole('textbox', { name: 'Reason', exact: true }).fill(REASON);
  await page.getByRole('button', { name: 'Review decision' }).press('Enter');
  await expect(page.getByTestId('decision-action-preview')).toContainText('Verification option 5');
  await expect(page.getByText('Choice recorded', { exact: true })).toHaveCount(0);
  expect(prepares).toBe(1);
  expect(confirms).toBe(0);
  await confirm(page);
  await expect(page.getByText('Choice recorded', { exact: true })).toBeVisible();
  for (const id of selected) await expect(page.getByText(id, { exact: true })).toBeVisible();
  await expect(page.getByText(REASON, { exact: true })).toBeVisible();
  expect(confirms).toBe(1);
});
