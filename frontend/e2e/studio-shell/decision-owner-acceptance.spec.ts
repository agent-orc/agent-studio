import { expect, test, type BrowserContext, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { setTheme } from '../helpers/theme';
import { NOW, action, common, deliveryDetail, known, openDesk, PROJECT } from '../fixtures/decision-desk';

test.setTimeout(240_000);

/**
 * AGT-5490: the group "Finished, only you can accept" on Decisions. The server
 * is mocked: REL-3 loses its proof before the confirmation is sent, so its
 * acceptance is refused while the two other selected cards are accepted.
 */
const DEVELOP = 'The review failed because develop was red at that time, not because of this card.';
const FINDING = 'The rollback note names the wrong release. The operator would restore version 41 instead of 42.';
const MISSING = 'There is no proof that build and tests passed for this delivery.';
const QUESTION = 'The card still has an open question.';
const REFUSAL = 'The gate report covers an earlier publication.';
const CHECK = `/projects/${PROJECT}/deploy?view=operations&afterMergeRun=window-81`;
const PICTURE = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 640 400"><rect width="640" height="400" fill="#dfe7f3"/>`
  + `<rect x="40" y="48" width="260" height="28" rx="6" fill="#2f5fb3"/><rect x="40" y="110" width="560" height="60" rx="10" fill="#fff"/>`
  + `<rect x="40" y="190" width="560" height="60" rx="10" fill="#fff"/></svg>`;
const ago = (hours: number) => new Date(Date.now() - hours * 3_600_000).toISOString();

const CARDS = [
  { key: 'REL-1', title: 'Show the release version on every host', short: 'The hosts page names the running release of each host.', hours: 75,
    sentence: DEVELOP, codes: ['evidence-red'], check: true },
  { key: 'REL-2', title: 'Write the rollback note with each release', short: 'Every release carries a note that says how to go back.', hours: 52,
    sentence: 'The last review found a problem: The rollback note names the wrong release.', codes: ['evidence-red'] },
  { key: 'REL-3', title: 'Keep the release log for a year', short: 'The release log stays readable for twelve months.', hours: 27,
    sentence: MISSING, codes: ['evidence-missing'] },
  { key: 'REL-4', title: 'Ask before a release starts on Friday', short: 'A Friday release needs one more answer.', hours: 20,
    sentence: QUESTION, codes: ['decision-open'], open: true },
] as const;

const occurrence = (key: string) => `human-review.ready|${PROJECT}|${key}`;

function item(card: (typeof CARDS)[number]) {
  return {
    id: occurrence(card.key), type: 'human-review.ready', title: card.title, project: PROJECT, cardKey: card.key, cards: [card.key],
    reason: 'Waiting for the acceptance.', observedAt: ago(card.hours), suggestedOperations: [], isDecision: true,
    ownerAcceptance: {
      codes: card.codes, sentence: card.sentence, selectable: !('open' in card), shortVersion: card.short,
      ...('check' in card ? { laterCheck: { sentence: 'A later full check with this change was green.', runId: 'window-81',
        tipSha: 'c'.repeat(40), finishedAtUtc: ago(3), href: CHECK } } : {}),
    },
  };
}

function detail(key: string) {
  const card = CARDS.find(entry => entry.key === key)!;
  const base = deliveryDetail(`r-${key}`, ['accept-with-reason']);
  const file = (path: string) => ({ path, sizeBytes: 2048, link: { label: path, href: `/api/tasks/${key}/results/${path}?project=${PROJECT}` } });
  return {
    ...base, occurrenceId: occurrence(key), subjectKey: key, title: card.title, shortText: card.short, permittedActions: [action('accept-with-reason')],
    delivery: { ...base.delivery, totals: { results: 3 }, results: known([file('hosts-page.svg'), file('hosts-page-dark.svg'), file('report.md')]),
      review: { attempts: [], acceptanceHint: { acceptable: false, reasons: [{ code: card.codes[0], detail: card.sentence,
        facts: [{ source: 'review-aspect', detail: card.sentence, finding: key === 'REL-2' ? FINDING : card.sentence }] }] } } },
  };
}

interface Server { open: string[]; posts: { key: string; body: Record<string, unknown>; ifMatch: string }[]; factor: boolean }

async function mockServer(page: Page, context: BrowserContext): Promise<Server> {
  const server: Server = { open: CARDS.map(card => card.key), posts: [], factor: true };
  await context.route('**/hubs/**', route => route.abort());
  await context.route('**/api/**', route => route.fulfill({ json: [] }));
  await stubMockedStudioSession(page, { auth: true, projectName: PROJECT });
  const shell: readonly (readonly [string | RegExp, unknown])[] = [
    ['**/api/environment**', { isDev: false, devTools: {} }], [/\/api\/v1\/studio\/runner\/status(\?|$)/, { projects: {} }],
    ['**/api/projects/settings**', {}], ['**/api/clients/*/defaults**', {}],
    ['**/api/clients/*/telemetry**', { points: [], findings: [], window: '14d' }],
    ['**/api/cli/quota**', { at: NOW, ttlSeconds: 600, snapshots: [] }],
    ['**/api/runner/orchestrator-feed**', { entries: [], generatedAtUtc: NOW }],
    ['**/api/usage/cockpit*', { clis: [], runs: [], slots: [], sources: {}, cost: { currency: 'USD', todayUsd: null, weekUsd: null, projects: [] } }],
  ];
  for (const [url, json] of shell) await page.route(url, route => route.fulfill({ json }));
  await common(context);
  await context.route('**/api/operator/attention', route => {
    const items = CARDS.filter(card => server.open.includes(card.key)).map(item);
    return route.fulfill({ json: { items, count: items.length, decisionCount: items.length } });
  });
  await context.route('**/api/operator/attention/detail', route => route.fulfill({ json: detail(route.request().postDataJSON().subjectKey) }));
  await context.route('**/results/*.svg**', route => route.fulfill({ contentType: 'image/svg+xml', body: PICTURE }));
  await context.route(`**/api/operator/attention/${PROJECT}/cards/*/accept-with-reason`, route => {
    const key = /cards\/([^/]+)\//.exec(route.request().url())![1];
    if (!server.factor) return route.fulfill({ status: 403, json: { error: 'step-up-required', message: 'Verify again.' } });
    server.posts.push({ key, body: route.request().postDataJSON(), ifMatch: route.request().headers()['if-match'] });
    const receipt = { id: `receipt-${key}`, intent: { project: PROJECT, subjectKey: key, occurrenceId: occurrence(key), action: 'accept-with-reason' },
      actor: 'Owner', recordedAtUtc: ago(0), evidence: [] };
    if (key === 'REL-3') return route.fulfill({ status: 409, json: { ...receipt, status: 'refused', failure: { error: 'gate', message: REFUSAL } } });
    server.open = server.open.filter(open => open !== key);
    return route.fulfill({ json: { ...receipt, status: 'applied', effect: { lane: '6-completed' } } });
  });
  return server;
}

const row = (page: Page, key: string) => page.getByTestId('decision-waiting-row').filter({ has: page.getByText(key, { exact: true }) });

test('the Owner accepts selected cards with one confirmation and a refused card keeps its reason', async ({ page, context }) => {
  const server = await mockServer(page, context);
  await openDesk(page);

  const group = page.getByTestId('owner-group');
  await expect(page.getByRole('heading', { name: 'Finished, only you can accept · 4' })).toBeVisible();
  await expect(group.getByTestId('decision-queue-row')).toHaveText(CARDS.map(card => card.title));
  for (const card of CARDS) await expect(row(page, card.key).getByTestId('owner-reason')).toHaveText(card.sentence);
  await expect(row(page, 'REL-1')).toContainText('3 d waiting');
  await expect(row(page, 'REL-1')).toContainText('The hosts page names the running release of each host.');
  await expect(page.getByTestId('owner-later-check')).toHaveCount(1);
  await expect(page.getByTestId('owner-later-check').getByRole('link')).toHaveAttribute('href', '#' + CHECK);

  // A card with an open question can only be opened.
  await expect(row(page, 'REL-4').getByRole('checkbox')).toHaveCount(0);
  await expect(row(page, 'REL-4').getByTestId('owner-accept')).toHaveCount(0);
  await expect(row(page, 'REL-4').getByRole('button', { name: 'Open card' })).toBeVisible();

  // The row opens in place.
  const more = row(page, 'REL-2').getByTestId('owner-more');
  await more.press('Enter');
  await expect(more).toHaveAttribute('aria-expanded', 'true');
  await expect(page.getByTestId('owner-detail-finding')).toContainText(FINDING);
  await expect(page.getByTestId('owner-detail-pictures').locator('img')).toHaveCount(2);
  await expect(page.getByTestId('owner-detail-result').getByRole('link')).toHaveText('report.md');
  await capture(page, 'group-open-row');
  await more.press('Enter');
  await expect(page.getByTestId('owner-detail-finding')).toHaveCount(0);

  await expect(page.getByTestId('owner-accept-selected')).toBeDisabled();
  await page.getByRole('checkbox', { name: 'Select REL-1' }).check();
  await expect(page.getByTestId('owner-accept-selected')).toHaveText('Accept 1 selected');
  await page.getByTestId('owner-select-all').check();
  await expect(page.getByTestId('owner-accept-selected')).toHaveText('Accept 3 selected');
  await capture(page, 'selection');

  await page.getByTestId('owner-accept-selected').press('Enter');
  const dialog = page.getByRole('dialog');
  await expect(dialog).toHaveAccessibleName('Accept 3 cards?');
  await expect(dialog.getByTestId('decision-batch-member')).toHaveCount(3);
  await expect(dialog).toContainText(DEVELOP);
  await expect(dialog.getByRole('textbox', { name: 'Reason for REL-3' })).toHaveValue(`Accepted by the Owner. ${MISSING}`);
  await expect(dialog.getByTestId('owner-confirm-submit')).toBeEnabled();
  await dialog.getByRole('textbox', { name: 'Reason for REL-2' }).fill('I corrected the note by hand.');
  expect(server.posts).toEqual([]);
  await capture(page, 'confirmation');

  await dialog.getByTestId('owner-confirm-submit').press('Enter');
  await expect(dialog.getByTestId('owner-confirm-summary')).toHaveText('2 of 3 cards accepted.');
  await expect(dialog).toHaveAccessibleName('Acceptance result');
  const outcomes = dialog.getByTestId('decision-batch-outcome');
  await expect(outcomes.filter({ hasText: 'REL-1' })).toHaveAttribute('data-outcome', 'applied');
  await expect(outcomes.filter({ hasText: 'REL-2' })).toHaveAttribute('data-outcome', 'applied');
  await expect(outcomes.filter({ hasText: 'REL-3' })).toHaveAttribute('data-outcome', 'failed');
  await expect(outcomes.filter({ hasText: 'REL-3' })).toContainText(REFUSAL);
  expect(server.posts.map(post => [post.key, post.ifMatch])).toEqual([['REL-1', 'card-r-REL-1'], ['REL-2', 'card-r-REL-2'], ['REL-3', 'card-r-REL-3']]);
  expect(server.posts[1].body).toMatchObject({ reason: 'I corrected the note by hand.', revision: 'r-REL-2', occurrenceId: occurrence('REL-2') });
  await capture(page, 'result');

  await expect(dialog.getByTestId('owner-confirm-done')).toBeFocused();
  await dialog.getByTestId('owner-confirm-done').press('Enter');
  await expect(dialog).toHaveCount(0);
  await expect(group.getByTestId('decision-queue-row')).toHaveText([CARDS[2].title, CARDS[3].title]);
});

test('one row is accepted on its own after the second factor', async ({ page, context }) => {
  const server = await mockServer(page, context);
  server.factor = false;
  await context.route('**/auth/step-up', route => {
    server.factor = true;
    return route.fulfill({ json: { profile: 'local', bootstrapRequired: false, authenticated: true, user: null } });
  });
  await openDesk(page);
  await page.getByRole('button', { name: 'Accept REL-2' }).press('Enter');
  const dialog = page.getByRole('dialog');
  await expect(dialog).toHaveAccessibleName('Accept this card?');
  await dialog.getByTestId('owner-confirm-submit').press('Enter');
  await expect(dialog.getByTestId('owner-confirm-factor')).toBeVisible();
  expect(server.posts).toEqual([]);
  await dialog.getByTestId('owner-confirm-code').fill('123456');
  await dialog.getByRole('button', { name: 'Verify and accept' }).press('Enter');
  await expect(dialog.getByTestId('owner-confirm-summary')).toHaveText('1 of 1 card accepted.');
  expect(server.posts.map(post => post.key)).toEqual(['REL-2']);
});

async function capture(page: Page, name: string): Promise<void> {
  const dir = process.env.JOB_RESULTS_DIR && join(process.env.JOB_RESULTS_DIR, 'owner-acceptance');
  if (dir) mkdirSync(dir, { recursive: true });
  for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
    await page.setViewportSize(viewport);
    expect(await page.getByTestId('studio-main').evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
    if (await page.getByRole('dialog').count() === 0)
      await page.getByRole('heading', { name: /Finished, only you can accept/ }).evaluate(element => element.scrollIntoView({ block: 'start' }));
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      if (dir) await page.screenshot({ path: join(dir, `${name}-${viewport.width}-${theme}.png`), animations: 'disabled' });
    }
  }
  await page.setViewportSize({ width: 1440, height: 900 });
}
