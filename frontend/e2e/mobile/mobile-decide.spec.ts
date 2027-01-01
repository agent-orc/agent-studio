import { expect, test, type Page, type Route } from '@playwright/test';
import {
  LONG_WORD, emptyCopy, expectFixedHeadingFits, expectLongWordFits, mockBackend as mockPhone, phoneCapture, setTheme,
} from '../helpers/mobile-phone';

/**
 * AGT-5592: `#/m/decide`. One list of everything that waits, the most urgent
 * first; a round over the most important questions; one question with the
 * reason it is asked, what waits and until when; an answer in own words or with
 * a comment; and the page after the answer. The backend is fully mocked; every
 * answer that would reach the server is recorded in `Backend.sent`.
 *
 * Screenshots of every state at 390x844 in light and dark go to
 * `JOB_RESULTS_DIR/mobile-decide/`.
 */

const capture = phoneCapture('mobile-decide');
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
  dueAt?: string; dueReason?: string;
}

const known = <T>(value: T) => ({ state: 'known', value });
const unavailable = { state: 'unavailable' };
const none = { label: 'Source', href: '/api/operator/attention' };
const project = { project: 'PROJ-1', projectName: 'Agent Studio' };
const ago = (hours: number) => new Date(Date.now() - hours * 3_600_000).toISOString();
const CLUSTER = 'Should both servers form one cluster?';
const RESTORE = 'Which restore path should we use?';
const VERSION = 'Put version v2.4 of project PROJ-1 into production';
const BACKUPS = 'Move the backups to the new disk';
const DOCUMENT = 'The way back after a lost server';
const waits = (...cards: [key: string, title: string, finished?: boolean][]) => cards.map(([key, title, finished]) => ({ key, title, ...(finished ? { finished } : {}) }));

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
      waitingSince: ago(50.5), heldCards: 3, choices: 3, recommended: 'Yes, with three nodes', dueAt: ago(-5), dueReason: 'The question asks for an answer by then.' },
    { ...project, occurrenceId: 'dossier|restore-plan|restore', subjectKind: 'dossier', subjectKey: 'restore-plan', decisionId: 'restore', group: 'questions',
      title: 'Which restore path should we use?', shortText: 'The nightly copy can come back in two ways.', waitingSince: ago(5.5), choices: 2,
      heldCards: 2, recommended: 'Cold copy' },
    { occurrenceId: 'operator-approval.pending|ap-1', subjectKind: 'attention', subjectKey: 'operator-approval.pending|ap-1', group: 'questions',
      title: 'Put version v2.4 of project PROJ-1 into production', shortText: 'The people who use this project get the new version.', waitingSince: ago(0.2), choices: 2,
      dueAt: ago(-20), dueReason: 'Then the request expires.' },
    { ...project, occurrenceId: 'human-review.ready|PROJ-1|ALPHA-7', subjectKind: 'card', subjectKey: 'ALPHA-7', cardKey: 'ALPHA-7', group: 'accept',
      title: 'Restore a server in one hour', shortText: 'A lost server comes back from the nightly copy. The test took 48 minutes.', waitingSince: ago(30.5), choices: 2 },
    { ...project, occurrenceId: 'human-review.ready|PROJ-1|ALPHA-8', subjectKind: 'card', subjectKey: 'ALPHA-8', cardKey: 'ALPHA-8', group: 'accept',
      title: 'Show the disk space of every host', shortText: 'The hosts page shows free space. A warning appears below ten percent.', waitingSince: ago(8.5), choices: 2 },
    { ...project, occurrenceId: 'escalation.opened|PROJ-1|ALPHA-9', subjectKind: 'card', subjectKey: 'ALPHA-9', cardKey: 'ALPHA-9', group: 'stuck',
      title: 'Move the backups to the new disk', shortText: 'The new disk is not mounted. The card needs to know where to write.', waitingSince: ago(20.5), heldCards: 1 },
  ];
}

/** Seven small questions without a date, and more finished results than the groups show. */
function manyItems(): Item[] {
  const small = ['How long do we keep the logs?', 'Which color marks a test host?', 'Do we keep the old start page?', 'Who reads the weekly report?',
    'May the search skip old notes?', 'How many copies do we keep?', 'Do we rename the test project?'];
  const results = Array.from({ length: 11 }, (_, index): Item => ({ ...project, occurrenceId: `human-review.ready|PROJ-1|DONE-${index}`, subjectKind: 'card',
    subjectKey: `DONE-${index}`, cardKey: `DONE-${index}`, group: 'accept', title: `Finished work number ${index + 1}`, shortText: 'It is ready.', waitingSince: ago(60 - index) }));
  return [...fixtures(), ...small.map((title, index): Item => ({ ...project, occurrenceId: `decision-card.opened|PROJ-1|SMALL-${index}`, subjectKind: 'card',
    subjectKey: `SMALL-${index}`, cardKey: `SMALL-${index}`, group: 'questions', title, shortText: 'It can wait.', waitingSince: ago(7 - index) })), ...results, ...ownerCards()];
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
    requester: known('team-member:prs_sam/session:s-1'), acceptsOwnAnswer: true,
    whatWaits: known(waits(['ALPHA-2', 'Move the websites to the new servers'], ['ALPHA-3', 'Test a lost server'], ['ALPHA-4', 'Write the plan for the move'], ['ALPHA-5', 'Order the third server', true])),
    cardRevision: `card-${revision}`, requiredDecider: 'owner', dueState: 'unscheduled',
    options: [{ id: 'websites', label: 'Only the websites', consequences: 'Coding work stays on its own server.' },
      { id: 'three', label: 'Yes, with three nodes', consequences: 'The websites move after a passed test.' },
      { id: 'no', label: 'No, keep them apart', consequences: 'Nothing changes.' }],
    recommendation: known({ optionId: 'three', reason: known('One failed server does not stop the websites.'), provenance: none }), permittedActions: actions('decide') };
  if (item.subjectKind === 'dossier') return { ...base, title: DOCUMENT, decisionKind: 'single', dossierRevision: null, dossierFingerprint: 'print-1', dossierResponses: [], acceptsOwnAnswer: true,
    whatWaits: known(waits(['ALPHA-20', 'Copy the backups at night'], ['ALPHA-21', 'Try the way back once'])),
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

/** AGT-5557: answers of the last seven days, the newest first. */
const ANSWERS = [
  { id: 'dossier|cluster-plan|window', ...project, title: 'When do the wikis move?', answer: 'On a weekday evening', answeredAt: ago(3), step: 'in-work' },
  { id: 'dossier|cluster-plan|readers', ...project, title: 'How do the readers learn about the move?', answer: 'By mail, one week before', answeredAt: ago(26), step: 'decided' },
  { id: 'dossier|cluster-plan|backup', ...project, title: 'How often is a backup made?', answer: 'Every night', answeredAt: ago(50), step: 'checked' },
  { id: 'dossier|cluster-plan|address', ...project, title: 'Do the addresses of the wikis stay the same?', answer: 'Yes, all of them', answeredAt: ago(75), step: 'live' },
];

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
  answers: typeof ANSWERS;
  /** The next answers of the card ALPHA-1 fail. */
  broken: boolean;
  /** What became of the document decision; null while the server does not send it. */
  progress: Record<string, unknown> | null;
}

/** The document behind the question about the restore path. */
function restoreDocument(backend: Backend): Record<string, unknown> {
  const open = backend.items.some(item => item.subjectKey === 'restore-plan');
  const option = (id: string, label: string) => `<div data-option-id="${id}" data-option-label="${label}">${label}</div>`;
  return { html: `<html><body><h1>${DOCUMENT}</h1><p>The nightly copy can come back in two ways.</p><section data-decision-id="restore" data-decision-kind="single" `
      + `data-recommended-option-id="cold"${open ? '' : ' data-decision-status="decided"'}><h2>${RESTORE}</h2>${option('cold', 'Cold copy')}${option('warm', 'Warm copy')}</section></body></html>`,
    revision: 'v1', fingerprint: 'print-1', workbench: { id: 'restore-plan', title: DOCUMENT, summary: 'The nightly copy can come back in two ways.', status: 'decision-pending',
      updatedAt: ago(5.5), openDecisionCount: open ? 1 : 0, recordedResponses: [], linkedTaskKeys: [],
      decisionEntries: open ? null : [{ id: 'E1', decisionId: 'restore', title: RESTORE, options: {}, status: 'decided', ...(backend.progress ? { progress: backend.progress } : {}) }] } };
}

function json(route: Route, body: unknown, status = 200): Promise<void> {
  return route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
}

async function mockBackend(page: Page, items = fixtures()): Promise<Backend> {
  const backend: Backend = { items, sent: [], requests: [], errors: [], revisions: {}, verified: false, briefStatus: 200, broken: false, progress: null, answers: [] };
  const drop = (key: string) => { backend.items = backend.items.filter(item => item.subjectKey !== key); };
  const take = (route: Route, key: string, answer: unknown) => {
    record(route);
    drop(key);
    return json(route, answer);
  };
  const record = (route: Route) => backend.sent.push({
    url: new URL(route.request().url()).pathname, body: route.request().postDataJSON() ?? {}, ifMatch: route.request().headers()['if-match'],
  });
  const boot = await mockPhone(page);
  backend.requests = boot.requests;
  backend.errors = boot.errors;
  await page.route('**/api/workspaces/*/team-members/brief', route => json(route, {
    team: { state: 'working', permission: 'valid', canRenew: true, members: 1, workingMembers: 1 }, activity: [],
    goals: [{ project: 'PROJ-1', key: 'PRO-G1', title: 'A lost server comes back in one hour', kind: 'goal', state: 'waiting-for-owner', steps: 2, stepsDone: 1 }],
    members: [{ id: 'prs_sam', name: 'Sam', role: 'Operations lead', department: 'Operations', state: 'working' }] }));
  await page.route('**/team-members/brief/goals/PROJ-1/PRO-G1', route => json(route, { who: 'The owner', steps: [], journal: [], responsible: { filled: false },
    page: { project: 'PROJ-1', key: 'restore-plan', title: DOCUMENT },
    goal: { project: 'PROJ-1', key: 'PRO-G1', title: 'A lost server comes back in one hour', kind: 'goal', state: 'waiting-for-owner', steps: 2, stepsDone: 1 },
    documents: [{ project: 'PROJ-1', key: 'restore-plan', title: DOCUMENT }] }));
  await page.route('**/api/projects/PROJ-1/workbenches/restore-plan', route => json(route, restoreDocument(backend)));
  await page.route('**/api/operator/attention/brief', route => backend.briefStatus === 200
    ? json(route, { counts: {}, items: backend.items, answers: backend.answers, unread: 0 }) : json(route, { error: 'broken' }, backend.briefStatus));
  await page.route('**/api/operator/attention/detail', route => {
    const query = route.request().postDataJSON() as { occurrenceId: string; revision?: string; view?: string };
    expect(query.view).toBe('brief');
    const item = backend.items.find(candidate => candidate.occurrenceId === query.occurrenceId);
    if (!item) return json(route, null, 404);
    const revision = backend.revisions[item.subjectKey] ?? 'r1';
    if (query.revision && query.revision !== revision) return json(route, { error: 'stale-revision' }, 412);
    return json(route, detailOf(item, revision));
  });
  await page.route('**/api/tasks/ALPHA-1/decision/reopen**', route => {
    record(route);
    backend.revisions['ALPHA-1'] = 'r2';
    backend.items = [...backend.items, { ...items.find(item => item.subjectKey === 'ALPHA-1')!, waitingSince: ago(0) }];
    return json(route, { decision: { status: 'reopened' }, targetState: '1' });
  });
  await page.route(/\/api\/tasks\/ALPHA-1\/decision(\?|$)/, route => {
    if (backend.broken) return json(route, { error: 'broken' }, 500);
    const { optionId, ownAnswer, rationale } = route.request().postDataJSON();
    const revision = backend.revisions['ALPHA-1'] ?? 'r1';
    if (route.request().headers()['if-match'] !== `card-${revision}`) {
      record(route);
      return json(route, { error: 'stale-card-revision' }, 412);
    }
    return take(route, 'ALPHA-1', { decision: { status: 'decided', chosenOptionId: optionId, ownAnswer, rationale }, targetState: '9' });
  });
  await page.route('**/api/projects/PROJ-1/workbenches/restore-plan/decisions/*', route => {
    const { responses } = route.request().postDataJSON();
    const answer = { success: true, revision: 'v2', fingerprint: 'print-2', decisionStage: 'succeeded', responses };
    if (route.request().url().endsWith('/prepare')) return json(route, { ...answer, decisionStage: 'prepared' });
    const optionIds = responses.at(-1).selectedOptionIds;
    return take(route, 'restore-plan', { ...answer, cardStarts: { movesAllowed: true, message: null, answers: [{ decisionId: 'restore', title: RESTORE, optionIds,
      cards: [{ key: 'ALPHA-20', title: 'Copy the backups at night', lane: '2-ready', status: optionIds.length ? 'started' : 'returned' }] }] } });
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

/** The phone writes no key, no lane code and no Markdown, and every control is a full touch target. */
async function expectFits(page: Page): Promise<void> {
  expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
  const small = await page.locator('.m-app button:visible, .m-app a.btn:visible, .m-app a.m-link:visible, .m-app .m-row:visible').evaluateAll(elements => elements
    .filter(element => element.getBoundingClientRect().height < 47.5 && !element.matches('.m-sheet-backdrop, .segmented__option')).map(element => element.textContent));
  expect(small, 'touch targets').toEqual([]);
  expect(await page.locator('.m-app').innerText()).not.toMatch(/(ALPHA|SMALL|DONE|OWN)-\d|team-member:|\*\*|[0-9]-ready/);
}

const items = (page: Page) => page.getByTestId('decide-item');
const row = (page: Page, text: string) => items(page).filter({ hasText: text }).getByRole('heading').getByRole('link');
const done = (page: Page) => page.getByTestId('decide-done-title');

async function choose(page: Page): Promise<void> {
  await answer(page).tap();
  await passUndo(page);
  await expect(done(page)).toHaveText('You decided');
}

test.use({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true, reducedMotion: 'reduce' });

test('one list: what is due today, what work waits for, and the rest', async ({ page }) => {
  const backend = await mockBackend(page);
  await open(page);
  await expect(page.getByTestId('mobile-page-title')).toHaveText('Decide');
  await expect(page.locator('.m-lead')).toHaveText('Two due today, work waits for 2 more. The rest can wait.');
  const groups = page.getByTestId('decide-group');
  await expect(groups.locator('.m-section')).toHaveText(['Due today', 'Work waits for it', 'When you have time']);
  await expect(groups.nth(0).getByTestId('decide-item').getByRole('heading').getByRole('link')).toHaveText([CLUSTER, VERSION]);
  await expect(groups.nth(0).getByTestId('decide-item')).toContainText(['Question · 3 cards wait for it', 'Permission · waiting 12 min']);
  await expect(groups.nth(0).getByTestId('decide-due')).toContainText([/^Until (today|tomorrow), \d\d:\d\d\. The question asks for an answer by then\.$/, 'Then the request expires.']);
  await expect(groups.nth(1).getByTestId('decide-item').getByRole('heading').getByRole('link')).toHaveText([RESTORE, BACKUPS]);
  await expect(groups.nth(1).locator('.m-row p')).toHaveText(['Document · 2 cards wait for it', 'Stuck · 1 card waits for it']);
  await expect(groups.nth(2).getByTestId('decide-item').getByRole('heading').getByRole('link')).toHaveText(['Restore a server in one hour', 'Show the disk space of every host']);
  await expect(groups.nth(2).locator('.m-row p').first()).toHaveText('Result · waiting 30 h');
  await expect(page.getByTestId('decide-results')).toHaveCount(0);
  await expect(page.getByTestId('mobile-tab-decide').locator('app-count-badge')).toHaveText('4');
  await expectFits(page);
  // The count also shows on the other pages.
  await open(page, '/#/m/read');
  await expect(page.getByTestId('mobile-tab-decide').locator('app-count-badge')).toHaveText('4');
  expect(backend.requests.filter(url => BOARD_TRAFFIC.test(url))).toEqual([]);
  expect(backend.errors).toEqual([]);
});

test('a long group shows five, and many finished results have a list of their own', async ({ page }) => {
  await mockBackend(page, manyItems());
  await open(page);
  const later = page.getByTestId('decide-group').nth(2);
  await expect(later.getByTestId('decide-item')).toHaveCount(5);
  await later.getByTestId('decide-more').tap();
  await expect(later.getByTestId('decide-item')).toHaveCount(7);
  await expect(later.getByTestId('decide-item').nth(5).getByRole('heading').getByRole('link'), 'the focus goes on with the new rows').toBeFocused();
  await expect(page.getByTestId('decide-more')).toHaveCount(0);
  await page.getByTestId('decide-results').getByRole('link').tap();
  await expect(page).toHaveURL(/#\/m\/decide\/results$/);
  await expect(page.locator('.m-lead')).toHaveText('15 cards wait for you to accept.');
  await expect(page.getByTestId('decide-section')).toHaveText(['Finished, only you can accept', 'Other finished cards']);
  await expect(items(page)).toHaveCount(15);
  await expect(items(page).first()).toContainText('Result · Only you can accept it');
  await expectFits(page);
  await row(page, 'Finished work number 3').tap();
  await expect(title(page)).toHaveText('Finished work number 3');
  await expect(page.getByTestId('decide-place')).toHaveText('Result');
  await page.getByTestId('mobile-page-back').tap();
  await expect(page.getByTestId('mobile-page-decide-results')).toBeVisible();
  await page.getByTestId('mobile-page-back').tap();
  await expect(page.getByTestId('mobile-page-decide')).toBeVisible();
});

test('a round of five is stopped, continued and finished', async ({ page }) => {
  const backend = await mockBackend(page);
  await page.clock.install();
  await open(page);
  const round = page.getByTestId('decide-round');
  await expect(round.getByRole('heading')).toHaveText('The 5 most important ones');
  await expect(page.getByTestId('decide-effort')).toHaveText('About 3 minutes. You can stop at any time.');
  await page.getByTestId('decide-start').tap();
  await expect(title(page)).toHaveText(CLUSTER);
  await expect(page.getByTestId('decide-place')).toHaveText('1 of 5');
  await choose(page);
  expect(backend.sent[0]).toMatchObject({ url: '/api/tasks/ALPHA-1/decision', ifMatch: 'card-r1', body: { optionId: 'three' } });
  await expect(page.getByTestId('decide-place'), 'the next question waits for a tap').toHaveText('1 of 5');
  await page.getByTestId('decide-next').tap();

  await expect(title(page)).toHaveText(VERSION);
  await expect(page.getByTestId('decide-place')).toHaveText('2 of 5');
  await page.getByTestId('decide-later').tap();
  await expect(title(page)).toHaveText(RESTORE);
  await page.getByTestId('mobile-page-back').tap();
  await expect(page).toHaveURL(/#\/m\/decide$/);
  await expect(page.getByTestId('decide-effort')).toHaveText('4 of 5 left. About 3 minutes.');
  await expect(page.getByTestId('decide-start')).toHaveText('Continue');

  await page.getByTestId('decide-start').tap();
  await expect(title(page)).toHaveText(RESTORE);
  await expect(page.getByTestId('decide-place')).toHaveText('3 of 5');
  await choose(page);
  await page.getByTestId('decide-next').tap();
  await expect(title(page)).toHaveText(BACKUPS);
  await page.getByTestId('decide-later').tap();
  await expect(page.getByTestId('decide-place')).toHaveText('5 of 5');
  await choose(page);
  await expect(page.getByTestId('decide-next')).toHaveText('Done');
  await page.getByTestId('decide-next').tap();
  await expect(page).toHaveURL(/#\/m\/decide$/);
  // The next round starts with what was left for later.
  await expect(round.getByRole('heading')).toHaveText('The 3 most important ones');
  await expect(page.getByTestId('decide-start')).toHaveText('Start');
  expect(backend.errors).toEqual([]);
});

test('a 120-character word fits the decision sheets and confirmation heading at both phone widths', async ({ page }) => {
  await mockBackend(page);
  await page.clock.install();
  await open(page);
  await row(page, CLUSTER).tap();
  const sheetHeading = page.getByTestId('mobile-sheet').getByRole('heading', { level: 2 });
  await page.getByTestId('decide-waits').tap();
  await expectFixedHeadingFits(sheetHeading);
  await page.keyboard.press('Escape');
  await page.getByTestId('decide-details').tap();
  await expectFixedHeadingFits(sheetHeading);
  await page.keyboard.press('Escape');
  await choose(page);
  await expectFixedHeadingFits(done(page));
});

test('a long question title stays inside the phone at 360 px', async ({ page }) => {
  await page.setViewportSize({ width: 360, height: 844 });
  const backend = await mockBackend(page);
  const item = backend.items[0];
  item.title = 'Which deployment should run after the maintenance window closes for ' + 'NorthRegion'.repeat(8) + '?';
  await open(page);
  await row(page, item.title).tap();
  await expect(title(page)).toHaveText(item.title);
  await expectFits(page);
  expect(await title(page).evaluate(el => el.scrollWidth - el.clientWidth)).toBeLessThanOrEqual(1);
});

test('a 120-character word fits the question heading at both phone widths', async ({ page }) => {
  const backend = await mockBackend(page);
  const item = backend.items[0];
  item.title = LONG_WORD;
  await open(page);
  await row(page, item.title).tap();
  await expectLongWordFits(title(page));
});

test('a 120-character word fits the second factor heading for approval at both phone widths', async ({ page }) => {
  await mockBackend(page);
  await page.clock.install();
  await open(page);
  await row(page, VERSION).tap();
  await page.getByTestId('decide-option-approve').tap();
  await answer(page).tap();
  await passUndo(page);
  await expectFixedHeadingFits(page.getByRole('dialog', { name: 'Second factor' }).getByRole('heading', { level: 2 }));
});

test('a question says why it is asked, what waits and who recommends what', async ({ page }) => {
  await mockBackend(page);
  await open(page);
  await row(page, CLUSTER).tap();
  await expect(page.getByTestId('decide-place')).toHaveText('Question');
  await expect(page.getByTestId('decide-why').locator('dt')).toHaveText(['Why you', 'Waits for it', 'When']);
  await expect(page.getByTestId('decide-why')).toContainText('Only the owner can decide this.');
  await expect(page.getByTestId('decide-when')).toContainText('The question asks for an answer by then.');
  await expect(page.getByTestId('decide-advice')).toContainText('Sam recommends “Yes, with three nodes”. One failed server does not stop the websites.');
  await page.getByTestId('decide-waits').tap();
  await expect(page.getByTestId('decide-waiting-cards').locator('.m-row')).toHaveText([
    'Move the websites to the new servers', 'Test a lost server', 'Write the plan for the move']);
  await expectFits(page);
  await page.goBack();
  await expect(page.getByTestId('mobile-sheet')).toHaveCount(0);
  await expect(title(page)).toHaveText(CLUSTER);
  await expect(page.getByRole('radio').last()).toContainText('Something else');
  await expect(answer(page)).toHaveText('Choose “Yes, with three nodes”');
  await page.getByTestId('decide-details').tap();
  await expect(page.getByTestId('decide-facts')).toContainText('Why now');
  await expectFits(page);
  await page.keyboard.press('Escape');

  // A stuck card without known facts leaves the rows out.
  await page.getByTestId('mobile-page-back').tap();
  await row(page, 'Restore a server').tap();
  await expect(page.getByTestId('decide-why').locator('dt')).toHaveText(['Why you']);
});

test('undo drops an answer unsent', async ({ page }) => {
  const backend = await mockBackend(page);
  await page.clock.install();
  await open(page);
  await row(page, CLUSTER).tap();
  await page.getByTestId('decide-option-websites').tap();
  await answer(page).tap();
  await expect(page.getByTestId('mobile-undo')).toContainText('You chose “Only the websites”');
  await page.clock.fastForward(3000);
  await page.getByTestId('mobile-undo-button').tap();
  await page.clock.fastForward(6000);
  expect(backend.sent).toEqual([]);
  await expect(title(page)).toHaveText(CLUSTER);
  await expect(page.getByTestId('decide-option-websites')).toHaveAttribute('aria-checked', 'true');
});

test('an own answer is sent as text, and the page after it says what continues', async ({ page }) => {
  const backend = await mockBackend(page);
  await page.clock.install();
  await open(page);
  await row(page, CLUSTER).tap();
  await page.getByTestId('decide-option-own-answer').tap();
  await expect(page.getByRole('radio', { checked: true })).toHaveCount(1);
  await expect(answer(page)).toBeDisabled();
  await page.getByTestId('decide-instruction').fill('Yes, but only after the backups work.');
  await expect(answer(page)).toHaveText('Send your answer');
  await expectFits(page);
  await choose(page);
  expect(backend.sent).toEqual([{ url: '/api/tasks/ALPHA-1/decision', ifMatch: 'card-r1', body: { ownAnswer: true, rationale: 'Yes, but only after the backups work.' } }]);
  await expect(page.getByTestId('decide-done-question')).toHaveText(CLUSTER);
  await expect(page.getByTestId('decide-done-answer')).toHaveText('Yes, but only after the backups work.');
  await expect(page.getByTestId('decide-done-effect')).toContainText('The team plans the next steps from your words.');
  await expect(page.getByTestId('decide-done-cards').locator('.m-row')).toHaveCount(3);
  await expect(page.getByTestId('decide-done-cards')).not.toContainText('Order the third server');
  await expectFits(page);

  // "Change the answer" opens the card again.
  await page.getByTestId('decide-change').tap();
  await expect(page.getByTestId('decide-notice')).toHaveText('The question is open again. Choose your new answer.');
  expect(backend.sent[1].url).toBe('/api/tasks/ALPHA-1/decision/reopen');
  await expect(title(page)).toHaveText(CLUSTER);
  await page.getByTestId('decide-option-no').tap();
  await choose(page);
  expect(backend.sent[2]).toMatchObject({ ifMatch: 'card-r2', body: { optionId: 'no' } });
  await expect(page.getByTestId('decide-done-answer')).toHaveText('No, keep them apart');
  expect(backend.errors).toEqual([]);
});

test('an answer with a comment shows both, and a document answer can be changed', async ({ page }) => {
  const backend = await mockBackend(page);
  await page.clock.install();
  await open(page);
  await row(page, RESTORE).tap();
  // The field shows at once and grows with the text (AGT-5555).
  const comment = page.getByRole('textbox', { name: 'Comment' });
  const lines = (count: number) => Array.from({ length: count }, (_, index) => `Reason ${index + 1}`).join('\n');
  const height = async () => (await comment.boundingBox())!.height;
  await expect(comment).toHaveAttribute('rows', '4');
  const fourRows = await height();
  expect(fourRows).toBeGreaterThan(80);
  await expect(page.getByTestId('decide-comment-help')).toHaveText('Say why, or what must be different.');
  await comment.fill(lines(7));
  await expect(comment).toHaveAttribute('rows', '7');
  await comment.fill(lines(20));
  await expect(comment).toHaveAttribute('rows', '12');
  expect(await height()).toBeGreaterThan(fourRows * 2.5);
  expect(await comment.evaluate(element => element.scrollHeight > element.clientHeight)).toBe(true);
  await expectFits(page);
  await comment.fill('Please test it once before Friday.');
  await expect(comment).toHaveAttribute('rows', '4');
  await choose(page);
  const responses = () => backend.sent.at(-1)!.body['responses'];
  expect(responses()).toEqual([{ decisionId: 'restore', kind: 'single', selectedOptionIds: ['cold'], comment: 'Please test it once before Friday.' }]);
  await expect(page.getByTestId('decide-done-answer')).toContainText('Cold copy');
  await expect(page.getByTestId('decide-done-comment')).toHaveText('Please test it once before Friday.');
  await expect(page.getByTestId('decide-done-cards')).toContainText('Copy the backups at night');
  await expect(page.getByTestId('decide-done-cards')).toContainText('Started');
  await expect(page.getByTestId('decide-done-step')).toHaveCount(0);

  backend.progress = { step: 'in-work', heldBy: null, cards: [{ key: 'ALPHA-21', title: 'Try the way back once', lane: '3-progress' }] };
  await page.getByTestId('decide-change').tap();
  await expect(title(page)).toHaveText(RESTORE);
  await page.getByTestId('decide-option-own-answer').tap();
  await page.getByTestId('decide-instruction').fill('Keep both ways.');
  await choose(page);
  expect(backend.sent.at(-1)!.body).toMatchObject({ expectedFingerprint: 'print-2' });
  expect(responses()).toEqual([{ decisionId: 'restore', kind: 'single', selectedOptionIds: [], comment: 'Keep both ways.', ownAnswer: true }]);
  await expect(page.getByTestId('decide-done-step')).toContainText('In work');
  await expect(page.getByTestId('decide-done-cards')).toContainText('Try the way back once');
  await expectFits(page);
  expect(backend.errors).toEqual([]);
});

test('an answer that failed stays "Not sent" here and on the list until it is sent', async ({ page }) => {
  const backend = await mockBackend(page);
  backend.broken = true;
  await page.clock.install();
  await open(page);
  await row(page, CLUSTER).tap();
  await page.getByTestId('decide-option-own-answer').tap();
  await page.getByTestId('decide-instruction').fill('Use both.');
  await answer(page).tap();
  await passUndo(page);
  const notSent = page.getByTestId('mobile-not-sent');
  await expect(notSent).toContainText('Not sent');
  await expect(notSent).toContainText('Your answer was not saved. Please try again.');
  await expect(done(page)).toHaveCount(0);
  await expect(page.getByTestId('decide-instruction')).toHaveValue('Use both.');
  await page.getByTestId('mobile-page-back').tap();
  await expect(page.getByTestId('decide-failure')).toContainText(CLUSTER);
  await expect(items(page)).toHaveCount(6);
  await page.getByTestId('decide-failure').getByRole('link').tap();
  await expect(page.getByTestId('decide-instruction'), 'the entered text is still there').toHaveValue('Use both.');
  backend.broken = false;
  await page.getByTestId('mobile-not-sent-retry').tap();
  await expect(done(page)).toBeVisible();
  expect(backend.sent.map(sent => sent.body)).toEqual([{ ownAnswer: true, rationale: 'Use both.' }]);
  await expect(notSent).toHaveCount(0);
});

test('Back leads to where the question was opened: Today, a document and a goal', async ({ page }) => {
  await mockBackend(page);
  await page.clock.install();
  await open(page, '/#/m/today');
  await page.getByTestId('today-need').first().getByRole('link').tap();
  await expect(title(page)).toHaveText(CLUSTER);
  await choose(page);
  await page.getByTestId('decide-stop').tap();
  await expect(page).toHaveURL(/#\/m\/today$/);
  await expect(page.getByTestId('mobile-page-today')).toBeVisible();

  await open(page, '/#/m/read/PROJ-1/restore-plan');
  await page.getByTestId('read-question-page').tap();
  await expect(title(page)).toHaveText(RESTORE);
  await page.getByTestId('mobile-page-back').tap();
  await expect(page).toHaveURL(/#\/m\/read\/PROJ-1\/restore-plan$/);
  await expect(page.getByTestId('mobile-page-title')).toHaveText(DOCUMENT);

  await open(page, '/#/m/team/goal/PROJ-1/PRO-G1');
  await page.getByTestId('team-goal-decisions').getByRole('link').tap();
  await expect(title(page)).toHaveText(RESTORE);
  // An answer in progress survives a look at the document.
  await page.getByTestId('decide-option-warm').tap();
  await page.getByTestId('decide-document').getByRole('link').tap();
  await expect(page.getByTestId('mobile-page-title')).toHaveText(DOCUMENT);
  await page.getByTestId('mobile-page-back').tap();
  await expect(page.getByTestId('decide-option-warm')).toHaveAttribute('aria-checked', 'true');
  await page.getByTestId('mobile-page-back').tap();
  await expect(page.getByTestId('mobile-page-team-goal')).toBeVisible();
});

test('an approval asks for one second factor and takes a note', async ({ page }) => {
  const backend = await mockBackend(page);
  await page.clock.install();
  await open(page);
  await row(page, VERSION).tap();
  await expect(page.getByTestId('decide-place')).toHaveText('Permission');
  await expect(page.getByTestId('decide-can-undo')).toHaveText('Can be undone: yes, by deploying the earlier version again.');
  await expect(page.getByTestId('decide-agent-words')).toContainText('Reason in the words of Release agent, not checked by Studio');
  await expect(page.locator('.m-actions').getByTestId('decide-unseen')).toContainText('too long to show');
  await expect(page.getByTestId('decide-details')).toHaveText('Show the request');
  await expect(page.getByTestId('decide-option-own-answer'), 'an approval has no free answer').toHaveCount(0);
  await expect(answer(page), 'nothing is preselected without a recommendation').toBeDisabled();
  await page.getByTestId('decide-option-approve').tap();
  await page.getByTestId('decide-add-comment').tap();
  await page.getByTestId('decide-comment').fill('Only this version.');
  await answer(page).tap();
  await passUndo(page);

  // The server asks for the second factor; the call repeats once after it.
  await expect(page.getByRole('dialog', { name: 'Second factor' })).toBeVisible();
  await page.getByTestId('decide-factor-code').fill('123456');
  await page.getByRole('button', { name: 'Confirm', exact: true }).tap();
  await expect(done(page)).toBeVisible();
  await expect(page.getByTestId('decide-done-effect')).toContainText('The step may run once now.');
  await expect(page.getByTestId('decide-change')).toHaveCount(0);
  expect(backend.sent).toEqual(Array(2).fill({ url: '/api/auth/iam/operator-approvals/ap-1/approve', body: { note: 'Only this version.' }, ifMatch: undefined }));
  await page.getByTestId('decide-stop').tap();
  await expect(page).toHaveURL(/#\/m\/decide$/);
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
  await row(page, CLUSTER).tap();
  await expect(title(page)).toBeVisible();
  await page.getByTestId('decide-option-no').tap();
  backend.revisions['ALPHA-1'] = 'r2';
  await answer(page).tap();
  await passUndo(page);
  await expect(page.getByTestId('decide-notice')).toHaveText(CHANGED);
  await expect(title(page)).toHaveText(CLUSTER);
  await expect(page.getByTestId('decide-option-three')).toHaveAttribute('aria-checked', 'true');
  await choose(page);
  expect(backend.sent.map(sent => sent.ifMatch)).toEqual(['card-r1', 'card-r2']);
});

test('accepts one card and sends one back with an instruction', async ({ page }) => {
  const backend = await mockBackend(page);
  await page.clock.install();
  await open(page);
  await row(page, 'Restore a server in one hour').tap();
  await expect(page.getByTestId('decide-checks')).toContainText('Review passed');
  await expect(page.getByTestId('decide-checks')).toContainText('Tests passed');
  await expect(page.getByTestId('decide-pictures').locator('img')).toHaveCount(2);
  await page.getByTestId('decide-details').tap();
  await expect(page.getByTestId('decide-files').getByRole('link')).toHaveText(['Restore report', 'Restore page', 'Restore steps']);
  await page.keyboard.press('Escape');
  await expect(answer(page)).toHaveText('Accept');
  await choose(page);
  await expect(page.getByTestId('decide-done-effect')).toContainText('The work is done.');
  await page.getByTestId('decide-next').tap();

  await expect(title(page)).toHaveText('Show the disk space of every host');
  await expect(page.getByTestId('decide-blocked')).toHaveText('The tests of the combined version have not passed yet.');
  await expect(page.getByTestId('decide-option-accept')).toBeDisabled();
  await expect(answer(page)).toBeDisabled();
  await page.getByTestId('decide-option-send-back').tap();
  await expect(answer(page)).toHaveText('Send back');
  await expect(answer(page)).toBeDisabled();
  await page.getByTestId('decide-instruction').fill('Show the space in gigabytes.');
  await choose(page);
  await expect(page.getByTestId('decide-done-answer')).toHaveText('Send back: Show the space in gigabytes.');
  await page.getByTestId('decide-next').tap();
  await expect(page).toHaveURL(/#\/m\/decide$/);
  await expect(items(page)).toHaveCount(4);
  expect(backend.sent.map(sent => sent.url)).toEqual(['/api/operator/attention/PROJ-1/cards/ALPHA-7/accept', '/api/operator/attention/PROJ-1/cards/ALPHA-8/send-back']);
  expect(backend.sent[1].body).toMatchObject({ instruction: 'Show the space in gigabytes.', revision: 'r1' });
  expect(backend.errors).toEqual([]);
});

test('the cards only the Owner may accept name their reason, and one with an open question only opens', async ({ page }) => {
  const backend = await mockBackend(page, [...ownerCards(), ...fixtures()]);
  await page.clock.install();
  await open(page);
  await row(page, 'Show the release version on every host').tap();
  await expect(page.getByTestId('decide-owner-reason')).toContainText('The review failed because develop was red at that time, not because of this card.');
  await expect(page.getByTestId('decide-owner-check')).toContainText('A later full check with this change was green.');
  await expect(page.getByTestId('decide-owner-check').getByRole('link'))
    .toHaveAttribute('href', '#/projects/PROJ-1/deploy?view=operations&run=window-81');
  await expect(answer(page), 'an acceptance against open evidence is never preselected').toBeDisabled();
  await page.getByTestId('decide-option-accept').tap();
  await choose(page);
  await page.getByTestId('decide-stop').tap();

  await row(page, 'Ask before a release starts on Friday').tap();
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
  await row(page, BACKUPS).tap();
  await page.getByTestId('decide-instruction').fill('Write to the second disk.');
  await expect(answer(page)).toHaveText('Send instruction');
  await answer(page).tap();
  await expect(page.getByTestId('mobile-undo')).toBeVisible();
  await page.getByTestId('mobile-page-back').tap();
  await expect(items(page)).toHaveCount(5);
  await expect.poll(() => backend.sent.length).toBe(1);
  expect(backend.sent[0]).toMatchObject({ url: '/api/v1/projects/PROJ-1/tasks/ALPHA-9/continue', body: { prompt: 'Write to the second disk.', mode: 'steer' } });
});

test('another question opened during the undo time is not blocked by the answer on its way', async ({ page }) => {
  const backend = await mockBackend(page);
  await open(page);
  await row(page, CLUSTER).tap();
  await answer(page).tap();
  await expect(page.getByTestId('mobile-undo')).toBeVisible();
  await page.evaluate(() => { window.location.hash = '#/m/decide/' + encodeURIComponent('dossier|restore-plan|restore'); });
  await expect(title(page)).toHaveText(RESTORE);
  await expect.poll(() => backend.sent.length).toBe(1);
  await expect(page.getByTestId('mobile-undo')).toHaveCount(0);
  await expect(answer(page)).toHaveText('Choose “Cold copy”');
  await expect(answer(page)).toBeEnabled();
});

test('shows an empty list and a server error', async ({ page }) => {
  const backend = await mockBackend(page, []);
  await open(page);
  await expect(page.locator('.m-lead')).toHaveText('Nothing waits for you.');
  await expect(page.getByTestId('mobile-state-empty')).toBeVisible();
  await expect(page.getByTestId('decide-start')).toHaveCount(0);
  await expect(page.getByTestId('mobile-tab-decide').locator('app-count-badge')).toHaveCount(0);
  backend.briefStatus = 500;
  await emptyCopy(page);
  await page.reload();
  await expect(page.getByTestId('mobile-state-error')).toBeVisible();
  backend.briefStatus = 200;
  backend.items = fixtures();
  await page.getByTestId('mobile-state-retry').tap();
  await expect(items(page)).toHaveCount(6);
});

for (const theme of ['light', 'dark'] as const) {
  const shoot = async (page: Page, name: string) => {
    await expectFits(page);
    await capture(page, `${name}--${theme}`);
  };

  // PICTURE_STAGE=before takes the picture of a build without the feature and checks nothing else.
  test(`a recent answer shows how far it is in ${theme}`, async ({ page }) => {
    const backend = await mockBackend(page, fixtures().slice(1, 2));
    backend.answers = ANSWERS;
    await setTheme(page, theme);
    await open(page);
    await expect(items(page)).toHaveCount(1);
    const before = process.env['PICTURE_STAGE'] === 'before';
    if (!before) {
      const answers = page.getByTestId('decide-answered');
      await expect(answers).toHaveCount(4);
      await expect(answers.first()).toContainText('When do the wikis move?');
      await expect(answers.first()).toContainText('On a weekday evening');
      await expect(page.getByTestId('decide-answered-step')).toHaveText(['In work', 'Decided', 'Checked', 'Live']);
      // An answer is no open question: neither the count nor the round has it.
      await expect(page.locator('.m-lead')).toHaveText('Work waits for one answer.');
      await expect(page.getByTestId('mobile-tab-decide').locator('app-count-badge')).toHaveText('1');
      await expect(page.getByTestId('decide-round')).toHaveCount(0);
    }
    // Tall enough to show every answer in one picture.
    await page.setViewportSize({ width: 390, height: 1100 });
    await shoot(page, `answered-${before ? 'before' : 'after'}`);
    expect(backend.errors).toEqual([]);
  });

  test(`stores the option chosen for a question of a member in ${theme}`, async ({ page }) => {
    const backend = await mockBackend(page, [MEMBER]);
    await setTheme(page, theme);
    await page.clock.install();
    await open(page);
    await expect(page.getByTestId('decide-item')).toHaveCount(1);
    await expect(page.getByTestId('decide-item')).toContainText('Question · asked by Casey, Release manager · waiting 3 h');
    await shoot(page, 'member-list');
    await items(page).getByRole('link').tap();
    await expect(title(page)).toHaveText(MEMBER.title);
    await expect(page.getByTestId('decide-why')).toContainText('Asked by Casey, Release manager.');
    await expect(page.getByTestId('decide-advice')).toContainText('Casey recommends “After the weekend”.');
    await expect(page.getByTestId('decide-option-option-2')).toContainText('Support is back on Monday.');
    await expect(answer(page)).toHaveText('Choose “After the weekend”');
    await page.getByTestId('decide-option-option-1').tap();
    await shoot(page, 'member-question');
    await choose(page);
    await expect(page.getByTestId('decide-done-answer')).toHaveText('Today');
    await page.getByTestId('decide-next').tap();
    await expect(page).toHaveURL(/#\/m\/decide$/);
    await expect(page.getByTestId('decide-item'), 'the answered question is gone').toHaveCount(0);
    expect(backend.sent.map(({ url, body }) => [url, body])).toEqual([
      ['/api/workspaces/ws-1/team-members/items/pit_1/decision', { chosenOption: 'Today' }]]);
    expect(backend.errors).toEqual([]);
  });

  test(`a lost sign-in names its machines and opens the first one in ${theme}`, async ({ page }) => {
    const backend = await mockBackend(page, [SIGN_IN]);
    await setTheme(page, theme);
    await open(page);
    await expect(items(page)).toHaveCount(1);
    await expect(page.getByTestId('decide-round'), 'one question needs no round').toHaveCount(0);
    await shoot(page, 'sign-in-list');
    await items(page).getByRole('heading').getByRole('link').tap();
    await expect(title(page)).toHaveText(SIGN_IN.title);
    await expect(page.getByText('kori-1 (since 2026-12-27 08:52 UTC)')).toBeVisible();
    await shoot(page, 'sign-in-question');
    const link = page.getByTestId('decide-full-studio');
    await expect(link).toHaveText('Open agent-runner-01');
    await link.tap();
    await expect(page).toHaveURL(/#\/workspace\/settings\/environment\?host=agent-runner-01/);
    await expect(page.getByTestId('mobile-root')).toHaveCount(0);
    expect(backend.sent).toEqual([]);
  });

  test(`screenshots of the list in ${theme}`, async ({ page }) => {
    const backend = await mockBackend(page);
    await setTheme(page, theme);
    await open(page);
    await expect(items(page)).toHaveCount(6);
    await shoot(page, '01-list');
    await page.getByTestId('mobile-scroll').evaluate(scroller => { scroller.scrollTop = scroller.scrollHeight; });
    await shoot(page, '02-list-end');
    backend.items = manyItems();
    await page.reload();
    await page.getByTestId('decide-results').scrollIntoViewIfNeeded();
    await shoot(page, '03-list-long');
    await page.getByTestId('decide-results').getByRole('link').tap();
    await expect(items(page)).toHaveCount(15);
    await shoot(page, '04-results');
    backend.items = [];
    await open(page);
    await page.reload();
    await expect(page.getByTestId('mobile-state-empty')).toBeVisible();
    await shoot(page, '16-empty');
    await open(page, '/#/m/decide/' + encodeURIComponent('decision-card.opened|PROJ-1|GONE'));
    await expect(page.getByTestId('decide-already-answered')).toBeVisible();
    await shoot(page, '15-already-answered');
    backend.briefStatus = 500;
    await emptyCopy(page);
    await page.reload();
    await expect(page.getByTestId('mobile-state-error')).toBeVisible();
    await shoot(page, '17-error');
    expect(backend.errors).toEqual([]);
  });

  test(`screenshots of a question and its answer in ${theme}`, async ({ page }) => {
    const backend = await mockBackend(page);
    await setTheme(page, theme);
    await page.clock.install();
    await open(page);
    await page.getByTestId('decide-start').tap();
    await expect(page.getByTestId('decide-advice')).toContainText('Sam recommends');
    await shoot(page, '05-round-question');
    await page.getByTestId('decide-waits').tap();
    await expect(page.getByTestId('decide-waiting-cards')).toBeVisible();
    await shoot(page, '06-waiting-cards');
    await page.keyboard.press('Escape');
    await page.getByTestId('decide-comment').fill('Please start with the small one.');
    await page.getByTestId('decide-comment').scrollIntoViewIfNeeded();
    await shoot(page, '07-comment');
    await page.getByTestId('decide-option-own-answer').tap();
    await page.getByTestId('decide-instruction').fill('Yes, but only after the backups work.');
    await page.getByTestId('decide-instruction').scrollIntoViewIfNeeded();
    await shoot(page, '08-own-answer');
    await answer(page).tap();
    await expect(page.getByTestId('mobile-undo')).toBeVisible();
    await shoot(page, '09-undo');
    backend.broken = true;
    await page.clock.fastForward(5100);
    await expect(page.getByTestId('mobile-not-sent')).toBeVisible();
    await page.getByTestId('mobile-scroll').evaluate(scroller => { scroller.scrollTop = 0; });
    await shoot(page, '10-not-sent');
    await page.getByTestId('mobile-page-back').tap();
    await expect(page.getByTestId('decide-failure')).toBeVisible();
    await page.getByTestId('mobile-scroll').evaluate(scroller => { scroller.scrollTop = 0; });
    await shoot(page, '11-list-not-sent-and-continue');
    backend.broken = false;
    await page.getByTestId('decide-start').tap();
    await page.getByTestId('mobile-not-sent-retry').tap();
    await expect(page.getByTestId('decide-done-cards')).toBeVisible();
    await shoot(page, '12-after-own-answer');
    await page.getByTestId('decide-change').tap();
    await expect(page.getByTestId('decide-notice')).toBeVisible();
    await shoot(page, '13-change-the-answer');

    backend.progress = { step: 'in-work', heldBy: { title: 'Copy the backups at night' }, cards: [
      { key: 'ALPHA-20', title: 'Copy the backups at night', lane: '3-progress' }, { key: 'ALPHA-21', title: 'Try the way back once', lane: '2-ready' }] };
    await open(page, '/#/m/decide/' + encodeURIComponent('dossier|restore-plan|restore'));
    await expect(page.getByTestId('decide-document')).toBeVisible();
    await shoot(page, '18-document-question');
    await choose(page);
    await expect(page.getByTestId('decide-done-step')).toBeVisible();
    await shoot(page, '14-after-document-answer');
    expect(backend.errors).toEqual([]);
  });

  test(`screenshots of an approval, a result and a stuck card in ${theme}`, async ({ page }) => {
    const backend = await mockBackend(page, [...ownerCards(), ...fixtures()]);
    await setTheme(page, theme);
    await page.clock.install();
    const question = (key: string) => open(page, '/#/m/decide/' + encodeURIComponent(backend.items.find(item => item.subjectKey === key)!.occurrenceId));
    await question('operator-approval.pending|ap-1');
    await expect(title(page)).toHaveText(VERSION);
    await page.getByTestId('decide-option-approve').tap();
    await shoot(page, '20-approval');
    await answer(page).tap();
    await passUndo(page);
    await expect(page.getByRole('dialog', { name: 'Second factor' })).toBeVisible();
    await shoot(page, '21-second-factor');
    await page.keyboard.press('Escape');
    await question('ALPHA-7');
    await expect(page.getByTestId('decide-pictures')).toBeVisible();
    await shoot(page, '22-result');
    await page.getByTestId('decide-details').tap();
    await expect(page.getByTestId('decide-files')).toBeVisible();
    await shoot(page, '23-details-and-proof');
    await page.keyboard.press('Escape');
    await question('ALPHA-8');
    await expect(page.getByTestId('decide-blocked')).toBeVisible();
    await page.getByTestId('decide-option-send-back').tap();
    await page.getByTestId('decide-instruction').fill('Show the space in gigabytes.');
    await page.getByTestId('decide-instruction').scrollIntoViewIfNeeded();
    await shoot(page, '24-send-back');
    await question('ALPHA-9');
    await expect(page.getByTestId('decide-instruction')).toBeVisible();
    await shoot(page, '25-stuck');
    await question('OWN-1');
    await expect(page.getByTestId('decide-owner-check')).toBeVisible();
    await shoot(page, '26-only-the-owner');
    await question('ALPHA-1');
    backend.revisions['ALPHA-1'] = 'r2';
    await answer(page).tap();
    await passUndo(page);
    await expect(page.getByTestId('decide-notice')).toHaveText(CHANGED);
    await shoot(page, '27-question-changed');
    expect(backend.errors).toEqual([]);
  });
}
