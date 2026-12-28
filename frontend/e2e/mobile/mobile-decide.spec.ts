import { expect, test, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'fs';
import * as path from 'path';
import { emptyCopy } from '../helpers/mobile-phone';
import { stubMockedStudioSession } from '../helpers/mocked-shell';

/**
 * AGT-5395: `#/m/decide`. The list of everything that waits for the person and
 * the walk through one question after the other. The backend is fully mocked;
 * every answer that would reach the server is recorded in `Backend.sent`.
 *
 * Screenshots of every state at 390x844 in light and dark go to
 * `JOB_RESULTS_DIR/mobile-decide/`.
 */

const RESULTS_DIR = path.join(process.env.JOB_RESULTS_DIR?.trim()
  ? path.resolve(process.env.JOB_RESULTS_DIR)
  : path.resolve('test-results'), 'mobile-decide');
const BOARD_TRAFFIC = /\/api\/(?:v1\/)?tasks(?:[?]|$)|\/api\/v1\/studio\/board|\/hubs\//;
const CHANGED = 'This question has changed. Please look again.';
const PICTURE = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 640 400"><rect width="640" height="400" fill="#dfe7f3"/>`
  + `<rect x="40" y="48" width="260" height="28" rx="6" fill="#2f5fb3"/><rect x="40" y="110" width="560" height="60" rx="10" fill="#fff"/>`
  + `<rect x="40" y="190" width="560" height="60" rx="10" fill="#fff"/><rect x="40" y="270" width="380" height="60" rx="10" fill="#fff"/></svg>`;

type Group = 'questions' | 'accept' | 'stuck';
interface Item {
  occurrenceId: string; subjectKind: string; subjectKey: string; group: Group; title: string; shortText: string; waitingSince: string;
  project?: string; projectName?: string; cardKey?: string; decisionId?: string; heldCards?: number; choices?: number; recommended?: string;
  options?: string[]; member?: { workspaceId: string; instanceId: string; roleId: string; name: string; role: string };
  ownerReason?: { sentence: string; selectable: boolean; checkHref?: string };
}

const known = <T>(value: T) => ({ state: 'known', value });
const unavailable = { state: 'unavailable' };
const none = { label: 'Source', href: '/api/operator/attention' };
const project = { project: 'PROJ-1', projectName: 'Agent Studio' };
const ago = (hours: number) => new Date(Date.now() - hours * 3_600_000).toISOString();

/** AGT-5480: one request for all machines that lost the same sign-in. */
const SIGN_IN: Item = {
  occurrenceId: 'provider.sign-in-required|si-1', subjectKind: 'attention', subjectKey: 'provider.sign-in-required|si-1', group: 'questions',
  title: 'Sign in to Claude again on 2 machines', waitingSince: ago(0.1),
  shortText: 'The Owner has to sign in to Claude again on agent-runner-01 (since 2026-12-27 08:50 UTC) and kori-1 (since 2026-12-27 08:52 UTC). '
    + '12 waiting cards need Claude.',
};

/** AGT-5548: a question a team member asks; its item says what each option leads to. */
const MEMBER: Item = {
  ...project, occurrenceId: 'team-member-item|pit_1', subjectKind: 'team-member-item', subjectKey: 'pit_1', group: 'questions',
  title: 'When does version 2.5 go live?', shortText: 'The version is ready and tested.', waitingSince: ago(3.5), choices: 2,
  recommended: 'After the weekend', options: ['Today', 'After the weekend'],
  member: { workspaceId: 'ws-1', instanceId: 'TMI-2', roleId: 'release-manager', name: 'Casey', role: 'Release manager' },
};
const MEMBER_ITEM = {
  id: 'pit_1', kind: 'decision-request', state: 'open', title: MEMBER.title, body: 'The version is ready and tested. Without an answer nothing changes.',
  options: MEMBER.options, optionNotes: ['People get it at once.', 'Support is back on Monday.'], recommendedOption: MEMBER.recommended,
};

/** AGT-5490: finished cards that only the Owner may accept, the longest wait first. */
function ownerCards(): Item[] {
  const card = (key: string, title: string, shortText: string, hours: number, ownerReason: Item['ownerReason']): Item => ({ ...project,
    occurrenceId: `human-review.ready|PROJ-1|${key}`, subjectKind: 'card', subjectKey: key, cardKey: key, group: 'accept', title, shortText,
    waitingSince: ago(hours), choices: 2, ownerReason });
  return [
    card('OWN-1', 'Show the release version on every host', 'The hosts page names the running release of each host.', 75.5, { selectable: true,
      sentence: 'The review failed because develop was red at that time, not because of this card.',
      checkHref: '/projects/PROJ-1/deploy?view=operations&run=window-81' }),
    card('OWN-2', 'Ask before a release starts on Friday', 'A Friday release needs one more answer.', 20.5,
      { selectable: false, sentence: 'The card still has an open question.' }),
  ];
}

function fixtures(): Item[] {
  return [
    { ...project, occurrenceId: 'decision-card.opened|PROJ-1|ALPHA-1', subjectKind: 'card', subjectKey: 'ALPHA-1', cardKey: 'ALPHA-1', group: 'questions',
      title: 'Should both servers form one cluster?', shortText: 'Websites and coding work share two servers. One cluster decides where a program runs.',
      waitingSince: ago(50.5), heldCards: 3, choices: 3, recommended: 'Yes, with three nodes' },
    { ...project, occurrenceId: 'dossier|restore-plan|restore', subjectKind: 'dossier', subjectKey: 'restore-plan', decisionId: 'restore', group: 'questions',
      title: 'Which restore path should we use?', shortText: 'The nightly copy can come back in two ways.', waitingSince: ago(5.5), choices: 2,
      recommended: 'Cold copy' },
    { occurrenceId: 'operator-approval.pending|ap-1', subjectKind: 'attention', subjectKey: 'operator-approval.pending|ap-1', group: 'questions',
      title: 'Put version v2.4 of project PROJ-1 into production', shortText: 'The people who use this project get the new version.', waitingSince: ago(0.2), choices: 2 },
    { ...project, occurrenceId: 'human-review.ready|PROJ-1|ALPHA-7', subjectKind: 'card', subjectKey: 'ALPHA-7', cardKey: 'ALPHA-7', group: 'accept',
      title: 'Restore a server in one hour', shortText: 'A lost server comes back from the nightly copy. The test took 48 minutes.', waitingSince: ago(30.5), choices: 2 },
    { ...project, occurrenceId: 'human-review.ready|PROJ-1|ALPHA-8', subjectKind: 'card', subjectKey: 'ALPHA-8', cardKey: 'ALPHA-8', group: 'accept',
      title: 'Show the disk space of every host', shortText: 'The hosts page shows free space. A warning appears below ten percent.', waitingSince: ago(8.5), choices: 2 },
    { ...project, occurrenceId: 'escalation.opened|PROJ-1|ALPHA-9', subjectKind: 'card', subjectKey: 'ALPHA-9', cardKey: 'ALPHA-9', group: 'stuck',
      title: 'Move the backups to the new disk', shortText: 'The new disk is not mounted. The card needs to know where to write.', waitingSince: ago(20.5) },
  ];
}

function detailOf(item: Item, revision: string): Record<string, unknown> {
  const base = {
    occurrenceId: item.occurrenceId, subjectKind: item.subjectKind, subjectKey: item.subjectKey, project: item.project ?? null, revision,
    title: item.title, shortText: item.shortText, owner: { label: 'Card', href: `/api/tasks/${item.subjectKey}?project=PROJ-1` }, question: item.title,
    requester: known('Release team'), whyNow: 'The decision is open.', whatWaits: known([]), noAnswerOutcome: known('The work stays where it is.'),
    noAnswerAt: unavailable, options: [], recommendation: unavailable, permittedActions: [], safeChoice: unavailable, evidence: [],
    recordedChoice: unavailable, decisionId: item.decisionId ?? null,
  };
  const actions = (...ids: string[]) => ids.map(id => ({ id, owner: none, requiresReason: false }));
  if (item.subjectKey === 'ALPHA-1') return { ...base,
    whatWaits: known([{ key: 'ALPHA-2' }, { key: 'ALPHA-3' }, { key: 'ALPHA-4' }]), cardRevision: `card-${revision}`, requiredDecider: 'owner', dueState: 'unscheduled',
    options: [{ id: 'websites', label: 'Only the websites', consequences: 'Coding work stays on its own server.' },
      { id: 'three', label: 'Yes, with three nodes', consequences: 'The websites move after a passed test.' },
      { id: 'no', label: 'No, keep them apart', consequences: 'Nothing changes.' }],
    recommendation: known({ optionId: 'three', reason: known('One failed server does not stop the websites.'), provenance: none }), permittedActions: actions('decide') };
  if (item.subjectKind === 'dossier') return { ...base, decisionKind: 'single', dossierRevision: null, dossierFingerprint: 'print-1', dossierResponses: [],
    options: [{ id: 'cold', label: 'Cold copy', consequences: 'Slow, but it needs no second server.' }, { id: 'warm', label: 'Warm copy', consequences: 'Fast, but it costs more.' }],
    recommendation: known({ optionId: 'cold', reason: known('One hour is fast enough.'), provenance: none }), permittedActions: actions('decide-in-dossier') };
  if (item.occurrenceId === SIGN_IN.occurrenceId) return { ...base, question: null, whyNow: item.shortText, evidence: [
    { label: 'Open agent-runner-01', href: '/workspace/settings/environment?host=agent-runner-01' },
    { label: 'Open kori-1', href: '/workspace/settings/environment?host=kori-1' }] };
  if (item.subjectKind === 'attention') return { ...base, question: null, personStep: { kind: 'approval', canAct: true, evidence: [] } };
  const ready = item.subjectKey === 'ALPHA-7';
  const files = ready ? ['restore-report.html', 'restore-page.svg', 'restore-steps.svg'] : ['hosts-page.svg'];
  const sentence = { sentence: 'Bring one server back from the nightly copy.' };
  return { ...base, question: null,
    options: [], permittedActions: item.group === 'accept' ? actions('send-back', ...(ready ? ['accept'] : item.ownerReason ? ['accept-with-reason'] : [])) : [],
    recommendation: ready ? known({ optionId: 'accept', reason: known('Review and tests passed.'), provenance: none }) : unavailable,
    delivery: {
      cardRevision: `card-${revision}`, brief: { original: { state: 'known', goal: sentence, expectedOutput: {}, acceptance: {} } },
      totals: { results: files.length, commits: 2 }, readiness: item.group === 'accept' ? { readiness: ready ? 'ready' : 'integrated-unverified' } : null,
      results: known(files.map(file => ({ path: file, sizeBytes: 100, link: { label: file, href: `/api/tasks/${item.subjectKey}/results/${file}?project=PROJ-1` } }))),
      currentReview: known({ outcome: item.ownerReason ? 'ProductFailure' : 'Pass', buildTestsResult: ready ? 'passed' : item.ownerReason ? 'integration-red' : 'not-proven',
        aspects: [{ aspect: 'code', status: item.ownerReason ? 'block' : 'pass' }] }),
    } };
}

interface Sent { url: string; body: Record<string, unknown>; ifMatch?: string }
interface Backend {
  items: Item[];
  sent: Sent[];
  requests: string[];
  errors: string[];
  revisions: Record<string, string>;
  /** The approval route asks for a second factor until one was verified. */
  verified: boolean;
  briefStatus: number;
}

function json(route: Route, body: unknown, status = 200): Promise<void> {
  return route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
}

async function mockBackend(page: Page, items = fixtures()): Promise<Backend> {
  const backend: Backend = { items, sent: [], requests: [], errors: [], revisions: {}, verified: false, briefStatus: 200 };
  const drop = (key: string) => { backend.items = backend.items.filter(item => item.subjectKey !== key); };
  const take = (route: Route, key: string, answer: unknown) => {
    record(route);
    drop(key);
    return json(route, answer);
  };
  const record = (route: Route) => backend.sent.push({
    url: new URL(route.request().url()).pathname, body: route.request().postDataJSON() ?? {}, ifMatch: route.request().headers()['if-match'],
  });
  page.on('request', request => backend.requests.push(new URL(request.url()).pathname + new URL(request.url()).search));
  page.on('pageerror', error => backend.errors.push(error.stack ?? error.message));
  await page.route('**/hubs/**', route => route.abort());
  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page, { auth: true });
  await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {} }));
  await page.route('**/api/operator/attention/brief', route => backend.briefStatus === 200
    ? json(route, { counts: {}, items: backend.items, unread: 0 }) : json(route, { error: 'broken' }, backend.briefStatus));
  await page.route('**/api/operator/attention/detail', route => {
    const query = route.request().postDataJSON() as { occurrenceId: string; revision?: string; view?: string };
    expect(query.view).toBe('brief');
    const item = backend.items.find(candidate => candidate.occurrenceId === query.occurrenceId);
    if (!item) return json(route, null, 404);
    const revision = backend.revisions[item.subjectKey] ?? 'r1';
    if (query.revision && query.revision !== revision) return json(route, { error: 'stale-revision' }, 412);
    return json(route, detailOf(item, revision));
  });
  await page.route('**/api/tasks/ALPHA-1/decision**', route => {
    const revision = backend.revisions['ALPHA-1'] ?? 'r1';
    if (route.request().headers()['if-match'] !== `card-${revision}`) {
      record(route);
      return json(route, { error: 'stale-card-revision' }, 412);
    }
    return take(route, 'ALPHA-1', { decision: { status: 'decided', chosenOptionId: route.request().postDataJSON().optionId }, targetState: '9' });
  });
  await page.route('**/api/projects/PROJ-1/workbenches/restore-plan/decisions/*', route => {
    const { responses } = route.request().postDataJSON();
    const answer = { success: true, revision: 'v2', fingerprint: 'print-2', decisionStage: 'succeeded', responses };
    if (route.request().url().endsWith('/prepare')) return json(route, { ...answer, decisionStage: 'prepared' });
    return take(route, 'restore-plan', answer);
  });
  await page.route('**/api/auth/iam/operator-approvals', route => json(route, [{
    id: 'ap-1', principalId: 'agent', principalName: 'Release agent', operationTitle: 'Promote Stable', method: 'POST', path: '/api/deployments/promote',
    query: '', parameters: '{ "target": "stable" }', target: 'Agent Studio', instructionSource: 'owner-chat', reason: 'The release checks passed.', state: 'pending',
    explanation: { sentence: 'Put version v2.4 of project PROJ-1 into production', effect: 'The people who use this project get the new version.',
      undo: 'Can be undone: yes, by deploying the earlier version again.', contentNotice: 'This request is cut because it is too long to show.' },
  }]));
  await page.route('**/api/auth/iam/operator-approvals/ap-1/*', route => {
    if (backend.verified) return take(route, 'operator-approval.pending|ap-1', { id: 'ap-1', state: 'approved' });
    record(route);
    return json(route, { error: 'step-up-required', message: 'Verify again.' }, 403);
  });
  await page.route('**/auth/step-up', route => {
    backend.verified = true;
    return json(route, { profile: 'local', bootstrapRequired: false, authenticated: true, user: null });
  });
  await page.route('**/api/operator/attention/PROJ-1/cards/*/*', route => {
    const [, key, action] = /cards\/([^/]+)\/([^/?]+)/.exec(route.request().url())!;
    return take(route, key, { id: 'receipt', status: 'applied', intent: { action }, evidence: [], effect: { lane: '6-completed' } });
  });
  await page.route('**/api/v1/projects/PROJ-1/tasks/*/continue', route => take(route, 'ALPHA-9', { status: 'queued' }));
  await page.route('**/api/workspaces/ws-1/team-members/items/pit_1', route => json(route, MEMBER_ITEM));
  await page.route('**/api/workspaces/ws-1/team-members/items/pit_1/decision', route => take(route, 'pit_1',
    { ...MEMBER_ITEM, state: 'accepted', decisionOutcome: { state: 'accepted', chosenOption: route.request().postDataJSON().chosenOption } }));
  await page.route('**/results/*.svg**', route => route.fulfill({ contentType: 'image/svg+xml', body: PICTURE }));
  return backend;
}

async function open(page: Page, address = '/#/m/decide'): Promise<void> {
  await page.goto(address);
  await expect(page.getByTestId('mobile-root')).toBeVisible();
}

const title = (page: Page) => page.getByTestId('decide-title');
const answer = (page: Page) => page.getByTestId('decide-answer');

/** Let the five seconds of the undo bar pass on the fake clock. */
async function passUndo(page: Page): Promise<void> {
  await expect(page.getByTestId('mobile-undo')).toBeVisible();
  await page.clock.fastForward(5100);
}

async function expectFits(page: Page): Promise<void> {
  expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
  const small = await page.locator('.m-app button:visible, .m-app a.btn:visible').evaluateAll(elements => elements
    .filter(element => element.getBoundingClientRect().height < 42 && !element.classList.contains('m-sheet-backdrop')).map(element => element.textContent));
  expect(small, 'touch targets').toEqual([]);
}

test.use({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true, reducedMotion: 'reduce' });

test('lists what waits in three groups and counts questions and stuck cards on the tab', async ({ page }) => {
  const backend = await mockBackend(page);
  await open(page);
  await expect(page.getByTestId('mobile-page-title')).toHaveText('Decide');
  await expect(page.locator('.m-lead')).toHaveText('3 questions are waiting for you.');
  await expect(page.getByTestId('decide-effort')).toHaveText('3 questions, about 2 minutes');
  const items = page.getByTestId('decide-item');
  await expect(items).toHaveCount(3);
  await expect(items.first()).toContainText('Agent Studio · waiting 2 d');
  await expect(items.first()).toContainText('Recommended: Yes, with three nodes');
  await expect(page.getByTestId('mobile-tab-decide').locator('app-count-badge')).toHaveText('4');
  await page.getByTestId('decide-segment-accept').tap();
  await expect(items).toHaveCount(2);
  await page.getByTestId('decide-segment-stuck').tap();
  await expect(items).toHaveCount(1);
  await expect(page.locator('.m-app')).not.toContainText('ALPHA-');
  // The count also shows on the other pages.
  await open(page, '/#/m/read');
  await expect(page.getByTestId('mobile-tab-decide').locator('app-count-badge')).toHaveText('4');
  await expectFits(page);
  expect(backend.requests.filter(url => BOARD_TRAFFIC.test(url))).toEqual([]);
  expect(backend.errors).toEqual([]);
});

test('walks through three kinds of questions with one undo and one second factor', async ({ page }) => {
  const backend = await mockBackend(page);
  await page.clock.install();
  await open(page);
  await page.getByTestId('decide-start').tap();

  await expect(title(page)).toHaveText('Should both servers form one cluster?');
  await expect(page.getByTestId('decide-place')).toHaveText('1 of 3');
  await expect(page.getByTestId('decide-meta')).toHaveText('Waiting 2 d · holds 3 cards · can be changed later');
  await expect(page.getByRole('radio').first()).toHaveAttribute('aria-checked', 'true');
  await expect(answer(page)).toHaveText('Choose “Yes, with three nodes”');
  await page.getByTestId('decide-details').tap();
  await expect(page.getByTestId('decide-facts')).toContainText('ALPHA-2, ALPHA-3, ALPHA-4');
  await page.goBack();
  await expect(page.getByTestId('mobile-sheet')).toHaveCount(0);

  // Undo drops the answer unsent.
  await page.getByTestId('decide-option-websites').tap();
  await answer(page).tap();
  await expect(page.getByTestId('mobile-undo')).toContainText('You chose “Only the websites”');
  await page.clock.fastForward(3000);
  await page.getByTestId('mobile-undo-button').tap();
  await page.clock.fastForward(6000);
  expect(backend.sent).toEqual([]);
  await expect(title(page)).toHaveText('Should both servers form one cluster?');
  await page.getByTestId('decide-option-three').tap();
  await answer(page).tap();
  await passUndo(page);

  await expect(title(page)).toHaveText('Which restore path should we use?');
  await expect(page.getByTestId('decide-place')).toHaveText('2 of 3');
  const comment = page.getByRole('textbox', { name: 'Comment' });
  await expect(comment).toHaveAttribute('rows', '4');
  const height = async () => (await comment.boundingBox())!.height;
  const fourRows = await height();
  expect(fourRows).toBeGreaterThan(80);
  await expect(page.getByTestId('decide-comment-help')).toHaveText('Say why, or what must be different.');
  await comment.fill(Array.from({ length: 7 }, (_, index) => `Reason ${index + 1}`).join('\n'));
  await expect(comment).toHaveAttribute('rows', '7');
  await comment.fill(Array.from({ length: 20 }, (_, index) => `Reason ${index + 1}`).join('\n'));
  await expect(comment).toHaveAttribute('rows', '12');
  expect(await height()).toBeGreaterThan(fourRows * 2.5);
  expect(await comment.evaluate(element => element.scrollHeight > element.clientHeight)).toBe(true);
  await comment.fill('One hour is fast enough for us.');
  await expect(comment).toHaveAttribute('rows', '4');
  await expectFits(page);
  expect(backend.sent[0]).toMatchObject({ url: '/api/tasks/ALPHA-1/decision', ifMatch: 'card-r1', body: { optionId: 'three' } });
  await answer(page).tap();
  await passUndo(page);

  await expect(title(page)).toHaveText('Put version v2.4 of project PROJ-1 into production');
  expect(backend.sent[1].body).toMatchObject({ confirmed: true, expectedFingerprint: 'print-2',
    responses: [{ decisionId: 'restore', selectedOptionIds: ['cold'], comment: 'One hour is fast enough for us.' }] });
  await expect(page.getByTestId('decide-comment'), 'an approval takes no comment').toHaveCount(0);
  await expect(page.getByTestId('decide-can-undo')).toHaveText('Can be undone: yes, by deploying the earlier version again.');
  await expect(page.getByTestId('decide-agent-words')).toContainText('Reason in the words of Release agent, not checked by Studio');
  await expect(page.locator('.m-actions').getByTestId('decide-unseen')).toContainText('too long to show');
  await expect(page.getByTestId('decide-details')).toHaveText('Show the request');
  await expect(answer(page), 'nothing is preselected without a recommendation').toBeDisabled();
  await page.getByTestId('decide-option-approve').tap();
  await answer(page).tap();
  await passUndo(page);

  // The server asks for the second factor; the call repeats once after it.
  await expect(page.getByRole('dialog', { name: 'Second factor' })).toBeVisible();
  await page.getByTestId('decide-factor-code').fill('123456');
  await page.getByRole('button', { name: 'Confirm', exact: true }).tap();
  await expect(page).toHaveURL(/#\/m\/decide$/);
  await expect(page.locator('.m-lead')).toHaveText('No question is waiting for you.');
  expect(backend.sent.slice(2).map(sent => sent.url)).toEqual(Array(2).fill('/api/auth/iam/operator-approvals/ap-1/approve'));
  await expect(page.getByTestId('mobile-tab-decide').locator('app-count-badge')).toHaveText('1');
  expect(backend.requests.filter(url => BOARD_TRAFFIC.test(url))).toEqual([]);
  expect(backend.errors).toEqual([]);
});

test('closing the second factor sends nothing', async ({ page }) => {
  const backend = await mockBackend(page);
  await page.clock.install();
  await open(page, '/#/m/decide/' + encodeURIComponent('operator-approval.pending|ap-1'));
  await page.getByTestId('decide-option-reject').tap();
  await answer(page).tap();
  await passUndo(page);
  await expect(page.getByRole('dialog', { name: 'Second factor' })).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(page.getByTestId('decide-notice')).toHaveText('Nothing was sent. This answer needs your second factor.');
  await expect(answer(page)).toBeEnabled();
  expect(backend.sent).toHaveLength(1);
});

test('a changed question is loaded again and is not answered', async ({ page }) => {
  const backend = await mockBackend(page);
  await page.clock.install();
  await open(page);
  await page.getByTestId('decide-start').tap();
  await expect(title(page)).toBeVisible();
  await page.getByTestId('decide-option-no').tap();
  backend.revisions['ALPHA-1'] = 'r2';
  await answer(page).tap();
  await passUndo(page);
  await expect(page.getByTestId('decide-notice')).toHaveText(CHANGED);
  await expect(title(page)).toHaveText('Should both servers form one cluster?');
  await expect(page.getByTestId('decide-option-three')).toHaveAttribute('aria-checked', 'true');
  await answer(page).tap();
  await passUndo(page);
  await expect(title(page)).toHaveText('Which restore path should we use?');
  expect(backend.sent.map(sent => sent.ifMatch)).toEqual(['card-r1', 'card-r2']);
});

test('accepts one card and sends one back with an instruction', async ({ page }) => {
  const backend = await mockBackend(page);
  await page.clock.install();
  await open(page);
  await page.getByTestId('decide-segment-accept').tap();
  await page.getByTestId('decide-start').tap();
  await expect(title(page)).toHaveText('Restore a server in one hour');
  await expect(page.getByTestId('decide-checks')).toContainText('Review passed');
  await expect(page.getByTestId('decide-checks')).toContainText('Tests passed');
  await expect(page.getByTestId('decide-pictures').locator('img')).toHaveCount(2);
  await page.getByTestId('decide-proof').tap();
  await expect(page.getByTestId('decide-files').getByRole('link')).toHaveText(['Restore report', 'Restore page', 'Restore steps']);
  await page.keyboard.press('Escape');
  await expect(answer(page)).toHaveText('Accept');
  await answer(page).tap();
  await passUndo(page);

  await expect(title(page)).toHaveText('Show the disk space of every host');
  await expect(page.getByTestId('decide-blocked')).toHaveText('The tests of the combined version have not passed yet.');
  await expect(page.getByTestId('decide-option-accept')).toBeDisabled();
  await expect(answer(page)).toBeDisabled();
  await page.getByTestId('decide-option-send-back').tap();
  await expect(answer(page)).toHaveText('Send back');
  await expect(answer(page)).toBeDisabled();
  await page.getByTestId('decide-instruction').fill('Show the space in gigabytes.');
  await answer(page).tap();
  await passUndo(page);
  await expect(page).toHaveURL(/#\/m\/decide$/);
  await expect(page.getByTestId('mobile-state-empty')).toHaveText('No finished work waits for you.');
  expect(backend.sent.map(sent => sent.url)).toEqual(['/api/operator/attention/PROJ-1/cards/ALPHA-7/accept', '/api/operator/attention/PROJ-1/cards/ALPHA-8/send-back']);
  expect(backend.sent[1].body).toMatchObject({ instruction: 'Show the space in gigabytes.', revision: 'r1' });
  expect(backend.errors).toEqual([]);
});

test('walks the cards only the Owner may accept, and opens the one with an open question', async ({ page }) => {
  const backend = await mockBackend(page, [...ownerCards(), ...fixtures()]);
  await page.clock.install();
  await open(page);
  await page.getByTestId('decide-segment-accept').tap();
  await expect(page.getByTestId('decide-section')).toHaveText(['Finished, only you can accept · 2', 'Other finished cards · 2']);
  await expect(page.getByTestId('decide-effort').first()).toHaveText('2 finished cards, about 1 minute');
  await expect(page.getByTestId('decide-item').first()).toContainText('A later full check with this change was green.');
  await expectFits(page);
  await page.getByTestId('decide-start').first().tap();

  await expect(title(page)).toHaveText('Show the release version on every host');
  await expect(page.getByTestId('decide-place')).toHaveText('1 of 2');
  await expect(page.getByTestId('decide-owner-reason')).toHaveText('The review failed because develop was red at that time, not because of this card.');
  await expect(page.getByTestId('decide-owner-check').getByRole('link'))
    .toHaveAttribute('href', '#/projects/PROJ-1/deploy?view=operations&run=window-81');
  await expect(answer(page), 'an acceptance against open evidence is never preselected').toBeDisabled();
  await page.getByTestId('decide-option-accept').tap();
  await answer(page).tap();
  await passUndo(page);

  await expect(title(page)).toHaveText('Ask before a release starts on Friday');
  await expect(page.getByTestId('decide-option-accept')).toHaveCount(0);
  await expect(page.getByTestId('decide-full-studio')).toHaveText('Open card');
  await expect(page.getByTestId('decide-full-studio')).toHaveAttribute('href', '#/tasks/OWN-2');
  await expectFits(page);
  expect(backend.sent.map(sent => sent.url)).toEqual(['/api/operator/attention/PROJ-1/cards/OWN-1/accept-with-reason']);
  expect(backend.sent[0].body).toMatchObject({ reason: 'Chosen in the phone view. The review failed because develop was red at that time, not because of this card.' });
  expect(backend.requests.filter(url => BOARD_TRAFFIC.test(url))).toEqual([]);
  expect(backend.errors).toEqual([]);
});

test('gives a stuck card an instruction, and leaving the page sends it at once', async ({ page }) => {
  const backend = await mockBackend(page);
  await open(page);
  await page.getByTestId('decide-segment-stuck').tap();
  await expect(page.getByTestId('decide-item')).toHaveCount(1);
  await page.getByTestId('decide-item').getByRole('link').tap();
  await page.getByTestId('decide-instruction').fill('Write to the second disk.');
  await expect(answer(page)).toHaveText('Send instruction');
  await answer(page).tap();
  await expect(page.getByTestId('mobile-undo')).toBeVisible();
  await page.getByTestId('mobile-page-back').tap();
  await expect(page.getByTestId('mobile-state-empty')).toHaveText('Nothing is stuck.');
  await expect.poll(() => backend.sent.length).toBe(1);
  expect(backend.sent[0]).toMatchObject({ url: '/api/v1/projects/PROJ-1/tasks/ALPHA-9/continue', body: { prompt: 'Write to the second disk.', mode: 'steer' } });
});

test('"Later" goes on without an answer, and Back returns to the list', async ({ page }) => {
  const backend = await mockBackend(page);
  await open(page);
  await page.getByTestId('decide-start').tap();
  await expect(title(page)).toHaveText('Should both servers form one cluster?');
  await page.getByTestId('decide-later').tap();
  await expect(title(page)).toHaveText('Which restore path should we use?');
  await page.goBack();
  await expect(page.getByTestId('decide-item')).toHaveCount(3);
  await expect(page).toHaveURL(/#\/m\/decide$/);
  expect(backend.sent).toEqual([]);
});

test('another question opened during the undo time is not blocked by the answer on its way', async ({ page }) => {
  const backend = await mockBackend(page);
  await open(page);
  await page.getByTestId('decide-start').tap();
  await answer(page).tap();
  await expect(page.getByTestId('mobile-undo')).toBeVisible();
  await page.evaluate(() => { window.location.hash = '#/m/decide/' + encodeURIComponent('dossier|restore-plan|restore'); });
  await expect(title(page)).toHaveText('Which restore path should we use?');
  await expect.poll(() => backend.sent.length).toBe(1);
  await expect(page.getByTestId('mobile-undo')).toHaveCount(0);
  await expect(answer(page)).toHaveText('Choose “Cold copy”');
  await expect(answer(page)).toBeEnabled();
});

test('an answer that failed after the page was left shows on the list', async ({ page }) => {
  await mockBackend(page);
  await page.route('**/api/tasks/ALPHA-1/decision**', route => json(route, { error: 'broken' }, 500));
  await open(page);
  await page.getByTestId('decide-start').tap();
  await answer(page).tap();
  await page.getByTestId('mobile-page-back').tap();
  await expect(page.getByTestId('decide-failure')).toContainText('Should both servers form one cluster?');
  await expect(page.getByTestId('decide-failure')).toContainText('Your answer was not saved. Please try again.');
  await expect(page.getByTestId('decide-item')).toHaveCount(3);
});

test('shows an empty list and a server error', async ({ page }) => {
  const backend = await mockBackend(page, []);
  await open(page);
  await expect(page.getByTestId('mobile-state-empty')).toHaveText('No question waits for you.');
  await expect(page.getByTestId('decide-start')).toHaveCount(0);
  await expect(page.getByTestId('mobile-tab-decide').locator('app-count-badge')).toHaveCount(0);
  backend.briefStatus = 500;
  await emptyCopy(page);
  await page.reload();
  await expect(page.getByTestId('mobile-state-error')).toBeVisible();
  backend.briefStatus = 200;
  backend.items = fixtures();
  await page.getByTestId('mobile-state-retry').tap();
  await expect(page.getByTestId('decide-item')).toHaveCount(3);
});

for (const theme of ['light', 'dark'] as const) {
  test(`stores the option chosen for a question of a member in ${theme}`, async ({ page }) => {
    const backend = await mockBackend(page, [MEMBER]);
    await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
    mkdirSync(RESULTS_DIR, { recursive: true });
    await page.clock.install();
    await open(page);
    await expect(page.getByTestId('decide-item')).toHaveCount(1);
    await expect(page.getByTestId('decide-item')).toContainText('Agent Studio · asked by Casey, Release manager · waiting 3 h');
    await expectFits(page);
    await page.screenshot({ path: path.join(RESULTS_DIR, `member-list--${theme}.png`) });
    await page.getByTestId('decide-item').tap();
    await expect(title(page)).toHaveText(MEMBER.title);
    await expect(page.getByTestId('decide-option-option-2')).toContainText('Support is back on Monday.');
    await expect(answer(page)).toHaveText('Choose “After the weekend”');
    await page.getByTestId('decide-option-option-1').tap();
    await expectFits(page);
    await page.screenshot({ path: path.join(RESULTS_DIR, `member-question--${theme}.png`) });
    await answer(page).tap();
    await passUndo(page);
    await expect(page).toHaveURL(/#\/m\/decide$/);
    await expect(page.getByTestId('decide-item'), 'the answered question is gone').toHaveCount(0);
    expect(backend.sent.map(({ url, body }) => [url, body])).toEqual([
      ['/api/workspaces/ws-1/team-members/items/pit_1/decision', { chosenOption: 'Today' }]]);
    expect(backend.errors).toEqual([]);
  });

  test(`a lost sign-in names its machines and opens the first one in ${theme}`, async ({ page }) => {
    const backend = await mockBackend(page, [SIGN_IN]);
    await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
    mkdirSync(RESULTS_DIR, { recursive: true });
    await open(page);
    await expect(page.getByTestId('decide-item')).toHaveCount(1);
    await page.screenshot({ path: path.join(RESULTS_DIR, `sign-in-list--${theme}.png`) });
    await page.getByTestId('decide-item').tap();
    await expect(title(page)).toHaveText(SIGN_IN.title);
    await expect(page.getByText('kori-1 (since 2026-12-27 08:52 UTC)')).toBeVisible();
    await expectFits(page);
    await page.screenshot({ path: path.join(RESULTS_DIR, `sign-in-question--${theme}.png`) });
    const link = page.getByTestId('decide-full-studio');
    await expect(link).toHaveText('Open agent-runner-01');
    await link.tap();
    await expect(page).toHaveURL(/#\/workspace\/settings\/environment\?host=agent-runner-01/);
    await expect(page.getByTestId('mobile-root')).toHaveCount(0);
    expect(backend.sent).toEqual([]);
  });

  test(`the cards only the Owner may accept in ${theme}`, async ({ page }) => {
    await mockBackend(page, [...ownerCards(), ...fixtures()]);
    await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
    mkdirSync(RESULTS_DIR, { recursive: true });
    await open(page);
    await page.getByTestId('decide-segment-accept').tap();
    await expect(page.getByTestId('decide-section')).toHaveCount(2);
    await page.screenshot({ path: path.join(RESULTS_DIR, `owner-list--${theme}.png`) });
    for (const [name, card] of [['owner-question', 'OWN-1'], ['owner-open-question', 'OWN-2']]) {
      await open(page, '/#/m/decide/' + encodeURIComponent(`human-review.ready|PROJ-1|${card}`));
      await expect(page.getByTestId('decide-owner-reason')).toBeVisible();
      await expectFits(page);
      await page.screenshot({ path: path.join(RESULTS_DIR, `${name}--${theme}.png`) });
    }
  });

  test(`screenshots in ${theme}`, async ({ page }) => {
    const backend = await mockBackend(page);
    await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
    mkdirSync(RESULTS_DIR, { recursive: true });
    const shoot = async (name: string) => {
      await expectFits(page);
      // The sheet rises for 0.22 s; capture its resting place. An animation of a removed element is cancelled.
      await page.evaluate(() => Promise.all(document.getAnimations()
        .filter(animation => animation.effect?.getComputedTiming().iterations !== Infinity).map(animation => animation.finished.catch(() => undefined))));
      await page.screenshot({ path: path.join(RESULTS_DIR, `${name}--${theme}.png`) });
    };
    const question = (id: string) => open(page, '/#/m/decide/' + encodeURIComponent(id));
    await open(page);
    await expect(page.getByTestId('decide-item')).toHaveCount(3);
    await shoot('01-list-questions');
    await page.getByTestId('decide-segment-accept').tap();
    await shoot('02-list-accept');
    await page.getByTestId('decide-segment-stuck').tap();
    await shoot('03-list-stuck');
    await question(backend.items[0].occurrenceId);
    await expect(title(page)).toBeVisible();
    await shoot('04-question');
    await page.getByTestId('decide-details').tap();
    await expect(page.getByTestId('decide-facts')).toBeVisible();
    await shoot('05-more-details');
    await page.keyboard.press('Escape');
    await answer(page).tap();
    await expect(page.getByTestId('mobile-undo')).toBeVisible();
    await shoot('06-undo');
    await page.getByTestId('mobile-undo-button').tap();
    await page.getByTestId('decide-comment').fill('Coding work must not wait while the websites move.\nStart with one test node.');
    await page.getByTestId('decide-comment').scrollIntoViewIfNeeded();
    await shoot('16-comment');
    backend.revisions['ALPHA-1'] = 'r2';
    await answer(page).tap();
    await expect(page.getByTestId('decide-notice')).toHaveText(CHANGED, { timeout: 10_000 });
    await shoot('07-question-changed');
    await question('operator-approval.pending|ap-1');
    await expect(title(page)).toHaveText('Put version v2.4 of project PROJ-1 into production');
    await page.getByTestId('decide-option-approve').tap();
    await shoot('08-approval');
    await answer(page).tap();
    await expect(page.getByRole('dialog', { name: 'Second factor' })).toBeVisible({ timeout: 10_000 });
    await shoot('09-second-factor');
    await page.keyboard.press('Escape');
    await question(backend.items[3].occurrenceId);
    await expect(page.getByTestId('decide-pictures')).toBeVisible();
    await shoot('10-accept');
    await page.getByTestId('decide-proof').tap();
    await expect(page.getByTestId('decide-files')).toBeVisible();
    await shoot('11-proof');
    await page.keyboard.press('Escape');
    await question(backend.items[4].occurrenceId);
    await expect(page.getByTestId('decide-blocked')).toBeVisible();
    await shoot('12-accept-not-possible');
    await page.getByTestId('decide-option-send-back').tap();
    await page.getByTestId('decide-instruction').fill('Show the space in gigabytes.');
    await page.getByTestId('decide-instruction').scrollIntoViewIfNeeded();
    await shoot('13-send-back');
    await question(backend.items[5].occurrenceId);
    await expect(page.getByTestId('decide-instruction')).toBeVisible();
    await shoot('14-stuck');
    await question('decision-card.opened|PROJ-1|GONE');
    await expect(page.getByTestId('decide-already-answered')).toBeVisible();
    await shoot('15-already-answered');
    backend.items = [];
    await open(page);
    await page.reload();
    await expect(page.getByTestId('mobile-state-empty')).toBeVisible();
    await shoot('16-empty');
    backend.briefStatus = 500;
    await emptyCopy(page);
    await page.reload();
    await expect(page.getByTestId('mobile-state-error')).toBeVisible();
    await shoot('17-error');
    expect(backend.errors).toEqual([]);
  });
}
