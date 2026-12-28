import { expect, test, type Locator, type Page, type Route } from '@playwright/test';
import { PHONES, expectNoHorizontalOverflow, json, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { MANIFEST, detailOf, expectTouchTargets, mockRound, openRound, unlisted, type Question, type Traffic } from '../helpers/morning-round';

/**
 * AGT-5497: the open decisions of the project stand on the page of a member,
 * and the minutes (`#/apps/morning-round/<project>/minutes`) send the chosen
 * answers one after the other. The backend is mocked and records every request
 * that writes. Screenshots at 1440 and 390 px in light and dark go to
 * `JOB_RESULTS_DIR/morning-round-decisions/`.
 */

const DESKTOP = { viewport: { width: 1440, height: 900 } };
const PHONE = { viewport: PHONES[0], hasTouch: true, isMobile: true };
const MINUTES = '/#/apps/morning-round/fixture-project/minutes';
const memberPage = (role: string) => `/#/apps/morning-round/fixture-project/${role}`;
const store = phoneCapture('morning-round-decisions');
const project = { project: 'PROJ-001', projectName: 'Fixture Project', group: 'questions' };

function card(key: string, title: string, waitingSince: string, more: Partial<Question> = {}): Question {
  return { ...project, occurrenceId: `decision-card.opened|PROJ-001|${key}`, subjectKind: 'card', subjectKey: key, cardKey: key, title, waitingSince, ...more };
}

function approval(id: string, title: string, waitingSince: string): Question {
  const key = `operator-approval.pending|${id}`;
  return { group: 'questions', occurrenceId: key, subjectKind: 'attention', subjectKey: key, title, waitingSince, shortText: 'The people who use this project get the new version.' };
}

const CLUSTER = card('FIX-20', 'Should both servers form one cluster?', '2026-12-26T07:00:00Z',
  { shortText: 'Websites and coding work share two servers. One cluster decides where a program runs.', heldCards: 3 });
const RESTORE: Question = { ...project, occurrenceId: 'dossier|restore-plan|restore', subjectKind: 'dossier', subjectKey: 'restore-plan', decisionId: 'restore',
  title: 'Which restore path should we use?', shortText: 'The nightly copy can come back in two ways.', waitingSince: '2026-12-27T07:00:00Z' };
const DEMO = card('FIX-22', 'Should the demo server start by itself after an update?', '2026-12-27T15:00:00Z');
const SIGN_IN = card('FIX-23', 'Does the new sign-in replace the old one at once?', '2026-12-28T04:00:00Z');
const FIRST = card('FIX-30', 'Which server gets the next release first?', '2026-12-28T05:00:00Z');
const PROMOTE = approval('ap-1', 'Put version v2.4 of project Fixture Project into production', '2026-12-28T06:00:00Z');
const ROLLBACK = approval('ap-2', 'Deploy release v2.3 to Staging again', '2026-12-28T07:00:00Z');
const INCIDENT: Question = { ...project, occurrenceId: 'environment.incident-open|demo', subjectKind: 'attention', subjectKey: 'environment.incident-open|demo',
  title: 'Demo does not answer since the last update', shortText: 'The server is up, the program is not.', waitingSince: '2026-12-28T06:30:00Z' };
/** AGT-5548: a question of the quality lead; its item says what each option leads to. */
const ASKED: Question = { ...project, occurrenceId: 'team-member-item|pit_1', subjectKind: 'team-member-item', subjectKey: 'pit_1',
  title: 'Which sign-in bug gets a test before the next release?', shortText: 'Both bugs are new, and there is time for one test.', waitingSince: '2026-12-28T06:45:00Z',
  options: ['The lost second device', 'The slow first sign-in'],
  member: { workspaceId: 'ws-default', instanceId: 'TMI-4', roleId: 'quality-lead', name: 'Jordan', role: 'Quality lead' } };
const ASKED_ITEM = { id: 'pit_1', kind: 'decision-request', state: 'open', title: ASKED.title, body: ASKED.shortText, options: ASKED.options,
  optionNotes: ['Nobody is locked out again.', 'The first page opens in one second.'], recommendedOption: 'The lost second device' };
const ELSEWHERE = card('OTH-1', 'A question of another project', '2026-12-20T07:00:00Z', { project: 'PROJ-009' });

const OPTIONS: Record<string, { options: { id: string; label: string; consequences?: string }[]; recommended?: string }> = {
  'FIX-20': { options: [{ id: 'three', label: 'Yes, with three nodes', consequences: 'The websites move after a passed test.' },
    { id: 'websites', label: 'Only the websites', consequences: 'Coding work stays on its own server.' }, { id: 'no', label: 'No, keep them apart' }], recommended: 'three' },
  'restore-plan': { options: [{ id: 'cold', label: 'Cold copy', consequences: 'Slow, but it needs no second server.' },
    { id: 'warm', label: 'Warm copy', consequences: 'Fast, but it costs more.' }], recommended: 'cold' },
  'FIX-22': { options: [{ id: 'yes', label: 'Yes', consequences: 'The demo is back within a minute.' }, { id: 'no', label: 'No' }] },
  'FIX-23': { options: [{ id: 'once', label: 'Yes, at once', consequences: 'Everybody signs in again.' }, { id: 'later', label: 'After one week' }], recommended: 'later' },
  'FIX-30': { options: [{ id: 'staging', label: 'Staging', consequences: 'Production follows after one day.' }, { id: 'demo', label: 'Demo' }], recommended: 'staging' },
};

interface Sent { method: string; url: string; body: Record<string, unknown> | null; ifMatch?: string; headers?: string }
interface Backend extends Traffic {
  /** Every request that writes, in its order. */
  writes: Sent[];
  revisions: Record<string, string>;
  /** Cards whose answer the server cannot save. */
  broken: Set<string>;
  /** One verified second factor, used up by the next approval. */
  verified: boolean;
  /** Requests of answers on their way at the same time, at most. */
  parallel: number;
}

async function mockDecisions(page: Page, questions: Question[]): Promise<Backend> {
  let open = [...questions];
  let running = 0;
  const traffic = await mockRound(page);
  const backend: Backend = { ...traffic, writes: [], revisions: {}, broken: new Set(), verified: false, parallel: 0 };
  page.on('request', request => {
    const url = new URL(request.url());
    if (!url.pathname.startsWith('/api/') || request.method() === 'GET' || /\/(?:attention\/detail|orchestrator-chat\/recipient)$/.test(url.pathname)) return;
    backend.writes.push({ method: request.method(), url: url.pathname + url.search, body: request.postDataJSON(), ifMatch: request.headers()['if-match'] });
  });
  /** An answer takes a moment, so two at once would be seen. */
  const answer = async (route: Route, body: unknown, status = 200, taken?: string) => {
    backend.parallel = Math.max(backend.parallel, ++running);
    await new Promise(resolve => setTimeout(resolve, 60));
    running--;
    if (taken) open = open.filter(item => item.subjectKey !== taken);
    await route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
  };
  await page.route('**/api/operator/attention/brief', route => json(route, { counts: {}, unread: 0, items: open }));
  await page.route('**/api/operator/attention/detail', route => {
    const query = route.request().postDataJSON() as Question;
    const item = open.find(candidate => candidate.occurrenceId === query.occurrenceId);
    if (!item) return route.fulfill({ status: 404, body: '' });
    const revision = backend.revisions[item.subjectKey] ?? 'r1';
    const detail = detailOf({ ...item, title: revision === 'r1' ? item.title : `${item.title} And who watches it?` }, { ...OPTIONS[item.subjectKey], revision });
    if (item.subjectKind === 'dossier') return json(route, { ...detail, decisionKind: 'single', dossierRevision: null, dossierFingerprint: 'print-1', dossierResponses: [] });
    if (item.occurrenceId.startsWith('operator-approval')) return json(route, { ...detail, question: null, personStep: { kind: 'approval', canAct: true, evidence: [] } });
    return json(route, item === INCIDENT ? { ...detail, question: null } : detail);
  });
  await page.route('**/api/tasks/*/decision**', route => {
    const key = new URL(route.request().url()).pathname.split('/')[3];
    if (backend.broken.has(key)) return answer(route, { error: 'broken' }, 500);
    if (route.request().headers()['if-match'] !== `card-${backend.revisions[key] ?? 'r1'}`) return answer(route, { error: 'stale-card-revision' }, 412);
    return answer(route, { decision: { status: 'decided', chosenOptionId: route.request().postDataJSON().optionId }, targetState: '9' }, 200, key);
  });
  await page.route('**/api/workspaces/ws-default/team-members/items/pit_1', route => json(route, ASKED_ITEM));
  await page.route('**/api/workspaces/ws-default/team-members/items/pit_1/decision', route => answer(route,
    { ...ASKED_ITEM, state: 'accepted', decisionOutcome: { state: 'accepted', chosenOption: route.request().postDataJSON().chosenOption } }, 200, 'pit_1'));
  await page.route('**/api/projects/*/workbenches/restore-plan/decisions/*', route => {
    const result = { success: true, revision: 'v2', fingerprint: 'print-2', responses: route.request().postDataJSON().responses };
    return route.request().url().endsWith('/prepare') ? answer(route, { ...result, decisionStage: 'prepared' })
      : answer(route, { ...result, decisionStage: 'succeeded' }, 200, 'restore-plan');
  });
  await page.route('**/api/auth/iam/operator-approvals', route => json(route, [PROMOTE, ROLLBACK].map(item => ({
    id: item.occurrenceId.split('|')[1], principalId: 'agent', principalName: 'Release agent', operationTitle: 'Promote Stable', method: 'POST',
    path: '/api/deployments/promote', query: '', parameters: '{ "target": "stable" }', target: 'Fixture Project', instructionSource: 'owner-chat',
    reason: 'The release checks passed.', state: 'pending', explanation: { sentence: item.title, effect: item.shortText,
      undo: 'Can be undone: yes, by deploying the earlier version again.', contentNotice: null },
  }))));
  await page.route('**/api/auth/iam/operator-approvals/*/*', route => {
    if (!backend.verified) return answer(route, { error: 'step-up-required', message: 'Verify again.' }, 403);
    backend.verified = false;
    const id = new URL(route.request().url()).pathname.split('/').at(-2)!;
    return answer(route, { id, state: 'approved' }, 200, `operator-approval.pending|${id}`);
  });
  await page.route('**/auth/step-up', route => {
    backend.verified = true;
    return json(route, { profile: 'local', bootstrapRequired: false, authenticated: true, user: null });
  });
  return backend;
}

const question = (page: Page, item: Question): Locator => page.locator(`[data-testid="morning-round-question"][data-occurrence="${item.occurrenceId}"]`);
const row = (page: Page, item: Question): Locator => page.locator(`[data-testid="morning-round-minutes-row"][data-occurrence="${item.occurrenceId}"]`);
const result = (page: Page, item: Question): Locator => row(page, item).getByTestId('morning-round-result');
const count = (page: Page, role: string): Locator => page.getByTestId(`morning-round-open-${role}`);
const title = (page: Page): Locator => page.getByTestId('morning-round-minutes-title');
const choose = (page: Page, item: Question, option: string) => question(page, item).getByTestId(`morning-round-option-${option}`).check();
/** Follow the navigation, so the answers of the open page stay. */
const go = (page: Page, stop: string) => page.getByTestId(`morning-round-nav-${stop}`).click();

async function capture(page: Page, name: string): Promise<void> {
  await expect(page.locator('[aria-busy="true"]')).toHaveCount(0);
  await expectNoHorizontalOverflow(page, name);
  await page.evaluate(() => Promise.all([...document.images].map(image => image.decode())));
  await store(page, name);
}

async function confirmFactor(page: Page): Promise<void> {
  await page.getByTestId('morning-round-factor-code').fill('123456');
  await page.getByTestId('morning-round-factor').getByRole('button', { name: 'Confirm', exact: true }).click();
}

/** The board and the task list stay unread, and the manifest names every request. */
function expectListed(backend: Backend): void {
  expect(unlisted(backend, [...MANIFEST.reads, ...MANIFEST.actions]), 'every request is in the manifest').toEqual([]);
  expect(backend.errors).toEqual([]);
}

test.use({ timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce' });

for (const [width, options] of [[1440, DESKTOP], [390, PHONE]] as const) {
  test.describe(`at ${width} px`, () => {
    test.use(options);

    for (const theme of ['light', 'dark'] as const) {
      test(`three answers sent, one needs the second factor, one changed, one fails (${theme})`, async ({ page }) => {
        const backend = await mockDecisions(page, [ELSEWHERE, CLUSTER, RESTORE, DEMO, SIGN_IN, FIRST, PROMOTE, INCIDENT]);
        backend.broken.add('FIX-23');
        await setTheme(page, theme);
        await openRound(page, memberPage('chief-of-staff'));
        const shot = (name: string) => capture(page, `${name}-${width}--${theme}`);

        // The page of a member shows its questions, their options and what each one leads to.
        await expect(count(page, 'chief-of-staff')).toHaveText('4');
        await expect(count(page, 'release-manager')).toHaveText('2');
        await expect(count(page, 'deployment-hosting')).toHaveText('1');
        await expect(count(page, 'quality-lead')).toHaveCount(0);
        await expect(page.getByTestId('morning-round-nav-chief-of-staff')).toHaveAccessibleName(/4 open questions$/);
        await expect(page.getByTestId('morning-round-question')).toHaveCount(4);
        await expect(page.getByTestId('morning-round')).not.toContainText('another project');
        const cluster = question(page, CLUSTER);
        await expect(cluster).toContainText(CLUSTER.title);
        await expect(cluster).toContainText('The websites move after a passed test.');
        await expect(cluster.locator('.option').first()).toContainText('Recommended');
        await expect(cluster.getByRole('radio', { checked: true }), 'nothing is chosen for the person').toHaveCount(0);
        await cluster.scrollIntoViewIfNeeded();
        await shot('member-open');
        await choose(page, CLUSTER, 'websites');
        await choose(page, CLUSTER, 'three');
        await expect(cluster.getByTestId('morning-round-note')).toContainText('Noted in the minutes.');
        await expect(count(page, 'chief-of-staff')).toHaveText('3');
        await choose(page, RESTORE, 'cold');
        await choose(page, DEMO, 'yes');
        await choose(page, SIGN_IN, 'once');
        await expect(count(page, 'chief-of-staff')).toHaveCount(0);
        await cluster.scrollIntoViewIfNeeded();
        await shot('member-chosen');

        await go(page, 'release-manager');
        await expect(question(page, PROMOTE)).toContainText('Can be undone: yes, by deploying the earlier version again.');
        await expect(question(page, PROMOTE).getByTestId('morning-round-agent-words')).toContainText('Release agent');
        await choose(page, FIRST, 'staging');
        await choose(page, PROMOTE, 'approve');
        await question(page, PROMOTE).scrollIntoViewIfNeeded();
        await shot('member-approval');
        await go(page, 'deployment-hosting');
        await expect(question(page, INCIDENT).getByRole('radio')).toHaveCount(0);
        await expect(question(page, INCIDENT).getByRole('link')).toBeVisible();
        await question(page, INCIDENT).scrollIntoViewIfNeeded();
        await shot('member-elsewhere');

        // The minutes: nothing has left the page before "Send".
        await go(page, 'minutes');
        await expect(title(page)).toHaveText('6 of 7 decisions answered.');
        await expect(row(page, CLUSTER)).toContainText('Yes, with three nodes');
        await expect(row(page, CLUSTER)).toContainText('The websites move after a passed test.');
        await expect(row(page, INCIDENT)).toContainText('No answer yet');
        await shot('minutes-before');
        if (width === 390) await expectTouchTargets(page, 'minutes');
        await page.waitForTimeout(300);
        expect(backend.writes, 'no writing request before "Send"').toEqual([]);

        backend.revisions['FIX-22'] = 'r2';
        await page.getByTestId('morning-round-send').click();
        await expect(result(page, PROMOTE)).toHaveText('Waits for you');
        await expect(title(page)).toHaveText('3 sent, 4 still open.');
        for (const item of [CLUSTER, RESTORE, FIRST]) await expect(result(page, item)).toHaveText('Sent');
        await expect(result(page, DEMO)).toHaveText('Changed since you read it');
        await expect(result(page, SIGN_IN)).toHaveText('Not sent');
        await expect(row(page, SIGN_IN).getByTestId('morning-round-failure')).toHaveText('Your answer was not saved. Please try again.');
        await expect(row(page, INCIDENT)).toContainText('No answer yet');
        await expect(page.getByTestId('morning-round-factor')).toContainText(PROMOTE.title);
        await expect(count(page, 'chief-of-staff'), 'the changed and the failed one are open again').toHaveText('2');
        expect(backend.parallel, 'one after the other').toBe(1);
        expect(backend.writes.map(write => write.url.split('?')[0])).toEqual([
          '/api/tasks/FIX-20/decision',
          '/api/projects/PROJ-001/workbenches/restore-plan/decisions/prepare',
          '/api/projects/PROJ-001/workbenches/restore-plan/decisions/confirm',
          '/api/tasks/FIX-22/decision', '/api/tasks/FIX-23/decision', '/api/tasks/FIX-30/decision',
          '/api/auth/iam/operator-approvals/ap-1/approve',
        ]);
        await shot('minutes-sent');
        if (width === 390) {
          await expectTouchTargets(page, 'minutes after sending');
          await page.getByTestId('morning-round-factor').scrollIntoViewIfNeeded();
          await shot('minutes-factor');
        }

        await confirmFactor(page);
        await expect(result(page, PROMOTE)).toHaveText('Sent');
        await expect(page.getByTestId('morning-round-factor')).toHaveCount(0);
        await expect(title(page)).toHaveText('4 sent, 3 still open.');

        // The changed question shows its new text and asks again; the failed answer is still there.
        await row(page, DEMO).getByTestId('morning-round-change').click();
        await expect(question(page, DEMO).getByRole('heading')).toBeFocused();
        await expect(question(page, DEMO).getByRole('radio').first()).toBeVisible();
        await expect(question(page, DEMO).getByRole('heading')).toBeInViewport();
        await expect(question(page, DEMO)).toContainText('And who watches it?');
        await expect(question(page, DEMO).getByTestId('morning-round-changed')).toBeVisible();
        await expect(question(page, DEMO).getByRole('radio', { checked: true })).toHaveCount(0);
        await expect(question(page, SIGN_IN).getByTestId('morning-round-option-once')).toBeChecked();
        await shot('member-changed');
        await choose(page, DEMO, 'no');
        backend.broken.clear();
        backend.writes.length = 0;
        await go(page, 'minutes');
        await page.getByTestId('morning-round-send').click();
        await expect(title(page)).toHaveText('6 sent, 1 still open.');
        expect(backend.writes.map(write => [write.url.split('?')[0], write.body?.['optionId'], write.ifMatch])).toEqual([
          ['/api/tasks/FIX-22/decision', 'no', 'card-r2'], ['/api/tasks/FIX-23/decision', 'once', 'card-r1'],
        ]);
        expectListed(backend);
      });

      test(`a member asks on its own page, and the minutes send the chosen option (${theme})`, async ({ page }) => {
        const backend = await mockDecisions(page, [CLUSTER, ASKED, PROMOTE]);
        await setTheme(page, theme);
        await openRound(page, memberPage('quality-lead'));
        await expect(count(page, 'quality-lead')).toHaveText('1');
        await expect(count(page, 'chief-of-staff')).toHaveText('1');
        await expect(count(page, 'release-manager'), 'the word release in the title does not move it').toHaveText('1');
        const asked = question(page, ASKED);
        await expect(page.getByTestId('morning-round-question')).toHaveCount(1);
        await expect(asked).toContainText('Asked by Jordan, Quality lead');
        await expect(asked.locator('.option').first()).toContainText('Recommended');
        await expect(asked).toContainText('Nobody is locked out again.');
        await choose(page, ASKED, 'option-2');
        await expect(count(page, 'quality-lead')).toHaveCount(0);
        await asked.scrollIntoViewIfNeeded();
        await capture(page, `asked-chosen-${width}--${theme}`);
        await go(page, 'release-manager');
        await choose(page, PROMOTE, 'approve');
        await go(page, 'minutes');
        await expect(row(page, ASKED)).toContainText('The slow first sign-in');
        await expect(row(page, ASKED)).toContainText('The first page opens in one second.');
        await page.waitForTimeout(300);
        expect(backend.writes, 'no writing request before "Send"').toEqual([]);
        await page.getByTestId('morning-round-send').click();
        await expect(result(page, PROMOTE)).toHaveText('Waits for you');
        await expect(result(page, ASKED)).toHaveText('Sent');
        expect(backend.parallel, 'one after the other').toBe(1);
        expect(backend.writes.filter(write => write.url.includes('team-members')).map(write => [write.method, write.url, write.body])).toEqual([
          ['POST', '/api/workspaces/ws-default/team-members/items/pit_1/decision', { chosenOption: 'The slow first sign-in' }]]);
        await capture(page, `asked-minutes-${width}--${theme}`);
        await confirmFactor(page);
        await expect(result(page, PROMOTE)).toHaveText('Sent');
        // Nothing is left to send, so the page leaves without a question.
        await page.reload();
        await expect(title(page)).toHaveText('0 of 1 decision answered.');
        await expect(row(page, ASKED), 'the answered question is gone').toHaveCount(0);
        expectListed(backend);
      });
    }
  });
}

test.describe('desktop at 1440 px', () => {
  test.use(DESKTOP);

  test('each answer that waits has its own confirmation, and the way to change it stays', async ({ page }) => {
    const backend = await mockDecisions(page, [PROMOTE, ROLLBACK]);
    await openRound(page, memberPage('release-manager'));
    await choose(page, PROMOTE, 'approve');
    await choose(page, ROLLBACK, 'reject');
    await go(page, 'minutes');
    await page.getByTestId('morning-round-send').click();
    await expect(page.getByTestId('morning-round-factor')).toContainText('2 answers need your second factor, one after the other.');
    await expect(page.getByTestId('morning-round-factor')).toBeFocused();
    backend.writes.length = 0;
    await confirmFactor(page);
    await expect(page.getByTestId('morning-round-factor')).toContainText('One answer needs your second factor.');
    await expect(result(page, PROMOTE)).toHaveText('Sent');
    await expect(result(page, ROLLBACK)).toHaveText('Waits for you');
    await confirmFactor(page);
    await expect(title(page)).toHaveText('All sent. Have a good day.');
    expect(backend.writes.map(write => write.url)).toEqual([expect.stringMatching(/step-up$/), '/api/auth/iam/operator-approvals/ap-1/approve',
      expect.stringMatching(/step-up$/), '/api/auth/iam/operator-approvals/ap-2/reject']);
    expectListed(backend);
    await capture(page, 'minutes-done-1440--light');
  });

  test('asks before the round is left with answers that are not sent', async ({ page }) => {
    const backend = await mockDecisions(page, [CLUSTER, FIRST]);
    await page.goto('/#/workspace/settings/overview');
    await expect(page.getByTestId('app-shell')).toBeVisible();
    await openRound(page, memberPage('chief-of-staff'));
    const dialog = page.getByTestId('confirm-dialog');
    await choose(page, CLUSTER, 'no');

    // Inside the round nothing is asked, and the answer stays.
    await go(page, 'release-manager');
    await go(page, 'chief-of-staff');
    await expect(question(page, CLUSTER).getByTestId('morning-round-option-no')).toBeChecked();
    await expect(dialog).toHaveCount(0);

    const leave: [string, () => Promise<unknown>][] = [
      // Two pages of the round lie between.
      ['browser Back', () => page.evaluate(() => window.history.go(-3))],
      ['Studio', () => page.getByTestId('sub-app-studio').click()],
      ['a link to another page', () => page.getByTestId('morning-round-report-link').click()],
      ['a typed address', () => page.evaluate(() => { window.location.hash = '#/board'; })],
    ];
    for (const [way, step] of leave) {
      await step();
      await expect(dialog, way).toContainText('Leave without sending?');
      await expect(page.getByTestId('confirm-dialog-message')).toHaveText('You chose 1 answer that is not sent. It is lost when you leave the morning round.');
      if (way === 'Studio') await capture(page, 'leave-1440--light');
      await page.getByTestId('confirm-dialog-cancel').click();
      await expect(dialog).toHaveCount(0);
      await expect(page).toHaveURL(/fixture-project\/chief-of-staff$/);
      await expect(question(page, CLUSTER).getByTestId('morning-round-option-no'), `${way}: the answer stays`).toBeChecked();
    }

    await page.getByTestId('morning-round-report-link').click();
    await page.getByTestId('confirm-dialog-confirm').click();
    await expect(page.getByTestId('app-shell')).toBeVisible();
    await expect(page.getByTestId('sub-app-root')).toHaveCount(0);
    await page.goBack();
    await expect(question(page, CLUSTER).getByRole('radio', { checked: true }), 'the answer lived in the open page only').toHaveCount(0);
    await page.getByTestId('sub-app-studio').click();
    await expect(page.getByTestId('sub-app-root'), 'nothing chosen, nothing asked').toHaveCount(0);
    expect(backend.writes).toEqual([]);
  });

  test('the requests are those of the Decide page for the same question', async ({ page, context }) => {
    const questions = [CLUSTER, RESTORE, PROMOTE];
    const choices: Record<string, string> = { [CLUSTER.occurrenceId]: 'websites', [RESTORE.occurrenceId]: 'cold', [PROMOTE.occurrenceId]: 'approve' };
    const backend = await mockDecisions(page, questions);
    await openRound(page, memberPage('chief-of-staff'));
    await choose(page, CLUSTER, 'websites');
    await choose(page, RESTORE, 'cold');
    await go(page, 'release-manager');
    await choose(page, PROMOTE, 'approve');
    await go(page, 'minutes');
    await page.getByTestId('morning-round-send').click();
    await expect(result(page, PROMOTE)).toHaveText('Waits for you');

    const phone = await context.newPage();
    const decide = await mockDecisions(phone, questions);
    await phone.setViewportSize(PHONES[0]);
    for (const item of questions) {
      const before = decide.writes.length;
      await phone.goto('/#/m/decide/' + encodeURIComponent(item.occurrenceId));
      await phone.getByTestId(`decide-option-${choices[item.occurrenceId]}`).click();
      await phone.getByTestId('decide-answer').click();
      // Five seconds of undo pass before the page sends.
      await expect.poll(() => decide.writes.length, { timeout: 10_000 }).toBeGreaterThan(before);
      if (item !== PROMOTE) await expect(phone.getByTestId('decide-done-question')).toHaveText(item.title);
    }
    // Only the key of the operation is new for every answer.
    const plain = (writes: Sent[]) => writes.map(write => ({ ...write, body: write.body && { ...write.body, operationId: typeof write.body['operationId'] } }));
    expect(backend.writes).toHaveLength(4);
    expect(plain(backend.writes)).toEqual(plain(decide.writes));
  });
});

for (const width of [360, 768, 1024, 1280]) {
  test.describe(`at ${width} px`, () => {
    test.use({ viewport: { width, height: 900 } });

    test('the counts, a long question and the minutes stay inside the page', async ({ page }) => {
      const long = { ...CLUSTER, title: `${CLUSTER.title} ${'This question has a long title. '.repeat(3)}`.trim() };
      await mockDecisions(page, [long, RESTORE, FIRST, PROMOTE, INCIDENT]);
      await openRound(page, memberPage('chief-of-staff'));
      await expectTouchTargets(page, `member ${width} px`);
      await capture(page, `member-${width}--light`);
      await choose(page, long, 'three');
      await page.goto(MINUTES);
      await expect(row(page, long)).toContainText('Yes, with three nodes');
      await expectTouchTargets(page, `minutes ${width} px`);
      await capture(page, `minutes-${width}--light`);
      const cut = await page.locator('[data-testid="morning-round-rail"] .rail__word:visible, [data-testid="sub-app-name"]')
        .evaluateAll(words => words.filter(word => word.scrollWidth > word.clientWidth + 1).map(word => word.textContent));
      expect(cut, 'no word of the bar is cut').toEqual([]);
    });
  });
}
