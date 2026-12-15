import { expect, type BrowserContext, type Page } from '@playwright/test';

export const NOW = '2026-11-28T11:00:00Z';
export const PROJECT = 'release-control';
export const CARD = 'REL-12';
export const DELIVERY = 'review-rel-12';
export const DOSSIER = 'publication-checklist';
export const REASON = 'The current manifest matches the published evidence.';
export const TIMELINE = '/api/tasks/REL-12/timeline?project=release-control';
export const EVIDENCE = { label: 'Review evidence', href: '/api/tasks/REL-12/results/review.md?project=release-control' };
export const UNAVAILABLE = { state: 'unavailable' };
export const known = <T>(value: T) => ({ state: 'known', value });
export const receiptPath = (id: string) => `/api/operator/attention/${PROJECT}/receipts/${id}`;
export const dateFields = { observedAt: NOW, requester: known('Release coordinator'), noAnswerAt: UNAVAILABLE };
export const action = (id: string) => ({ id, requiresReason: true, owner: EVIDENCE });

export async function openDesk(page: Page, path = '/') {
  await page.goto(path, { waitUntil: 'domcontentloaded', timeout: 120_000 });
  if (path === '/') {
    const trigger = page.getByTestId('studio-attention-trigger');
    await expect(trigger).toBeVisible({ timeout: 120_000 });
    await trigger.press('Enter');
  }
  await expect(page.getByRole('heading', { name: path.includes('/decision-desk') ? 'Decision Desk' : 'Needs decision' })).toBeVisible({ timeout: 30_000 });
}

export async function common(context: BrowserContext, item?: object, dossierOpen?: () => boolean) {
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

export function attention(id: string, type: string, title: string) {
  return { id, type, title, project: PROJECT, cardKey: CARD, cards: [CARD], reason: title,
    observedAt: NOW, suggestedOperations: [], isDecision: true };
}

export function deliveryDetail(revision: string, actions: string[], sha?: string) {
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
