import { expect, test, type Page } from '@playwright/test';
import type { SampleResult } from '../../src/app/features/sub-apps/look-and-voice/models/look-samples';
import { LOOK, PROJECT, SAMPLES, STORED, mockLook, type LookBackend } from '../helpers/look-and-voice';
import { PHONES, boardTraffic, chooseFullStudio, expectNoHorizontalOverflow, json, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { expectTouchTargets, unlisted } from '../helpers/morning-round';
import { mockSetup } from '../helpers/morning-round-setup';

/**
 * AGT-5550: "Look and voice". The backend is mocked and stores what the page
 * sends. Nothing is written before "Save", and a save changes the team once.
 * Screenshots at 1440 and 390 px in light and dark go to
 * `JOB_RESULTS_DIR/look-and-voice/`, the answers of a try alone to `answers/`.
 */

const START = '/#/apps/look-and-voice/PROJ-001/TMI-1';
const MEMBERS = '[data-testid="look-members"]';
const store = phoneCapture('look-and-voice');
const storeAnswers = phoneCapture('answers');

/** A try that ended at the time limit, with one answer that never came and one that failed. */
const OVER_TIME: SampleResult = { tokens: 900, samples: SAMPLES.samples.map((sample, at) => at === 0 ? sample
  : { ...sample, draft: { text: null, error: at === 1 ? 'time-limit' : 'model-failed' }, comparison: null }) };
const OVER_TIME_TOKENS = 'This try used 900 tokens. Answers that took longer than 60 seconds are not counted.';

async function open(page: Page, address = START): Promise<void> {
  await page.goto(address);
  await expect(page.getByTestId('look-and-voice')).toBeVisible();
}

const large = (page: Page) => page.getByTestId('look-picture-large').getAttribute('src');
const faces = (page: Page) => page.locator(`${MEMBERS} img`).evaluateAll(images => images.map(image => image.getAttribute('src')));
const publishes = (backend: LookBackend) => backend.writes.filter(write => write.method === 'POST');

/** Every request is in the manifest, and the board stays closed. */
function expectListed({ traffic }: LookBackend): void {
  expect(unlisted(traffic, [...LOOK.reads, ...LOOK.actions]), 'every request is in the manifest').toEqual([]);
  expect(boardTraffic(traffic), 'board, task list or live board connection').toEqual([]);
  expect(traffic.errors).toEqual([]);
}

async function setSlider(page: Page, key: string, value: number): Promise<void> {
  await page.getByTestId(`look-tone-${key}`).fill(String(value));
}

/** The frame scrolls inside itself, so a screenshot of everything needs a window as high as the page. */
async function captureWhole(page: Page, name: string, shoot: () => Promise<void> = () => store(page, name)): Promise<void> {
  const { width, height } = page.viewportSize()!;
  const more = await page.getByTestId('sub-app-page').evaluate(area => area.scrollHeight - area.clientHeight);
  await page.setViewportSize({ width, height: height + more });
  await page.evaluate(() => Promise.all([...document.images].map(image => image.decode())));
  await shoot();
  await page.setViewportSize({ width, height });
}

/** The answer rows, their indicators and the token line, large enough to read. */
const captureAnswers = (page: Page, name: string) => captureWhole(page, name, () => storeAnswers(page, name, page.getByTestId('look-samples')));

test.use({ timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce' });

test.describe('desktop at 1440 px', () => {
  test.use({ viewport: { width: 1440, height: 900 } });

  test('a set, a suggestion, a colour and the tone are saved with one change of the team', async ({ page }) => {
    const backend = await mockLook(page);
    await open(page);
    await expect(page.locator(`${MEMBERS} b`)).toHaveText(['Rowan', 'Casey', 'Sam', 'Jordan', 'Riley', 'Quinn', 'Avery', 'Ellis']);
    await expect(page.getByTestId('look-state')).toHaveText('These are suggestions. Save them to use them.');
    await expect(page.getByTestId('look-line')).toHaveValue('Orders what reaches the Owner and leaves the rest out.');
    await expect(page.getByTestId('look-style-text')).toHaveText('Tone: dry humour, brief. Habit: Stays calm and names first what stops without the Owner.');

    // The set changes all pictures at once.
    const flowers = await faces(page);
    await page.getByTestId('look-set-toys').click();
    await expect.poll(async () => (await faces(page)).filter((face, at) => face === flowers[at])).toEqual([]);
    expect(new Set(await faces(page)).size).toBe(8);

    // A suggestion that another member has is not offered.
    const taken = (await faces(page)).slice(1);
    const suggestions = page.getByTestId('look-suggestion').locator('img');
    await expect(suggestions).toHaveCount(6);
    const offered = await suggestions.evaluateAll(images => images.map(image => image.getAttribute('src')));
    expect(offered.filter(offer => taken.includes(offer))).toEqual([]);
    await page.getByTestId('look-suggestion-3').click();
    await expect(page.getByTestId('look-picture-large')).toHaveAttribute('src', offered[2]!);
    expect((await faces(page))[0]).toBe(offered[2]);
    await page.getByTestId('look-shuffle').click();
    await expect.poll(() => suggestions.first().getAttribute('src')).not.toBe(offered[0]);

    const colours = page.getByTestId('look-colour').locator('img');
    await expect(colours).toHaveCount(6);
    const colour = await colours.nth(4).getAttribute('src');
    await page.getByTestId('look-colour-5').click();
    await expect(page.getByTestId('look-picture-large')).toHaveAttribute('src', colour!);

    // Each member keeps its picture of a set until the page closes.
    const chosen = await faces(page);
    await page.getByTestId('look-set-flowers').click();
    await expect.poll(() => faces(page)).toEqual(flowers);
    await page.getByTestId('look-set-toys').click();
    await expect.poll(() => faces(page)).toEqual(chosen);

    await setSlider(page, 'warmth', 90);
    await setSlider(page, 'humour', 50);
    await page.getByTestId('look-habit').fill('Names the owner of every step');
    await page.getByTestId('look-line').fill('Keeps the day short.');
    await page.getByTestId('look-length-chat-3').check();
    await page.getByTestId('look-length-round-1').check();
    await expect(page.getByTestId('look-style-text')).toHaveText('Tone: warm, brief. Habit: Names the owner of every step.');
    await expect(page.getByTestId('look-state')).toHaveText('Not saved yet.');
    expect(backend.writes, 'nothing is written before Save').toEqual([]);

    const before = structuredClone(backend.definition);
    await page.getByTestId('look-save').click();
    await expect(page.getByTestId('look-state')).toHaveText('Saved for the whole team.');
    await expect(page.getByTestId('look-save')).toBeDisabled();
    expect(backend.writes.map(write => write.method), 'the pictures first, then the team once').toEqual([...Array<string>(8).fill('PUT'), 'POST']);
    const [publish] = publishes(backend);
    expect(publish).toMatchObject({ path: `${PROJECT}/publish`, body: { baseVersion: 'a'.repeat(40), reason: 'Changed look and voice.' } });
    const { presentationStyle, memberSettings, ...rest } = publish.body!.definition;
    const { memberSettings: settingsBefore, ...restBefore } = before;
    expect(rest).toEqual(restBefore);
    expect(presentationStyle).toEqual({ set: 'toys' });
    expect(Object.keys(memberSettings!)).toHaveLength(8);
    expect(memberSettings!['TMI-2']).toMatchObject(settingsBefore!['TMI-2']);
    expect(memberSettings!['TMI-1'].presentation).toMatchObject({
      line: 'Keeps the day short.', habit: 'Names the owner of every step', voice: 'Tone: warm, brief. Habit: Names the owner of every step.',
      tone: { warmth: 90, directness: 50, scepticism: 50, humour: 50, length: 15, formality: 50 }, answerLength: { chat: 3, alert: 1, round: 1, report: 4 }, speech: { voice: 'Gacrux', rate: 1 }, recipe: { set: 'toys' },
    });
    expect(backend.pictures.has(memberSettings!['TMI-1'].presentation!.portrait!)).toBe(true);

    // The saved team is what the page starts with next time.
    await page.reload();
    await expect(page.getByTestId('look-state')).toHaveText('No changes.');
    expect(await faces(page)).toEqual(chosen);
    await expect(page.getByTestId('look-habit')).toHaveValue('Names the owner of every step');

    // A change of the wording alone stores no picture again.
    backend.writes.length = 0;
    await page.getByTestId('look-line').fill('Keeps the day shorter.');
    await page.getByTestId('look-save').click();
    await expect(page.getByTestId('look-state')).toHaveText('Saved for the whole team.');
    expect(backend.writes.map(write => write.method)).toEqual(['POST']);
    expectListed(backend);
  });

  test('stored values come first, and Discard returns to them', async ({ page }) => {
    const backend = await mockLook(page, { presentationStyle: { set: 'birds' }, memberSettings: { 'TMI-4': { presentation: STORED } } });
    await open(page, '/#/apps/look-and-voice/PROJ-001/TMI-4');
    await expect(page.getByTestId('look-set-birds')).toHaveAttribute('aria-pressed', 'true');
    await expect(page.getByTestId('look-picture-name')).toHaveText('Owl, blue');
    await expect(page.getByTestId('look-line')).toHaveValue('Asks for the proof.');
    await expect(page.getByTestId('look-tone-scepticism')).toHaveValue('90');
    await expect(page.getByTestId('look-length-round-3')).toBeChecked();
    const discard = page.getByTestId('look-discard');
    await expect(discard).toBeDisabled();
    const pictures = await faces(page);

    await page.getByTestId('look-set-animals').click();
    await setSlider(page, 'scepticism', 10);
    await page.getByTestId('look-line').fill('Another line');
    await expect(page.getByTestId('look-style-text')).toContainText('trusting');
    // Leaving asks first.
    await page.getByTestId('sub-app-studio').click();
    const question = page.getByRole('alertdialog', { name: 'Leave without saving?' });
    await expect(question).toBeVisible();
    await question.getByRole('button', { name: 'Stay' }).click();
    await page.getByTestId('look-team').selectOption({ label: 'Workspace (workspace)' });
    await question.getByRole('button', { name: 'Stay' }).click();
    await expect(page.getByTestId('look-line')).toHaveValue('Another line');
    await expect(page.getByTestId('look-team')).toHaveValue('PROJ-001');

    await discard.click();
    await expect(page.getByTestId('look-line')).toHaveValue('Asks for the proof.');
    await expect(page.getByTestId('look-tone-scepticism')).toHaveValue('90');
    await expect(page.getByTestId('look-set-birds')).toHaveAttribute('aria-pressed', 'true');
    expect(await faces(page)).toEqual(pictures);
    await expect(discard).toBeDisabled();
    expect(backend.writes).toEqual([]);
    expectListed(backend);
  });

  test('a change by somebody else keeps the draft and offers the new version', async ({ page }) => {
    const backend = await mockLook(page);
    await open(page);
    await page.getByTestId('look-line').fill('My line');
    backend.version = 'b'.repeat(40);
    backend.definition = { ...backend.definition, memberSettings: { 'TMI-1': { presentation: { ...STORED, line: 'Their line' } } } };
    await page.getByTestId('look-save').click();
    const conflict = page.getByTestId('look-conflict');
    await expect(conflict).toContainText('Somebody else changed this team. Your draft is still here.');
    await expect(page.getByTestId('look-line')).toHaveValue('My line');
    await expect(page.getByTestId('look-save')).toBeDisabled();
    expect(publishes(backend)).toHaveLength(1);
    await captureWhole(page, 'conflict-1440--light');
    await page.getByTestId('look-load-new').click();
    await expect(page.getByTestId('look-line')).toHaveValue('Their line');
    await expect(conflict).toHaveCount(0);
    await page.getByTestId('look-line').fill('My line again');
    await page.getByTestId('look-save').click();
    await expect(page.getByTestId('look-state')).toHaveText('Saved for the whole team.');
    expect(publishes(backend).at(-1)!.body!.baseVersion).toBe('b'.repeat(40));
    expectListed(backend);
  });

  test('with saving switched off the page stays usable for trying out', async ({ page }) => {
    const backend = await mockLook(page);
    backend.saves.load = false;
    await open(page);
    const note = page.getByTestId('look-saves-off');
    await expect(note).toHaveText('Saving look and voice is switched off for this installation. You can try everything out here.');
    await page.getByTestId('look-set-patterns').click();
    await page.getByTestId('look-suggestion-1').click();
    await setSlider(page, 'warmth', 0);
    await expect(page.getByTestId('look-style-text')).toContainText('cool');
    await expect(page.getByTestId('look-save')).toBeDisabled();
    await expect(page.getByTestId('look-discard')).toBeEnabled();
    await captureWhole(page, 'saves-off-1440--light');
    expect(backend.writes).toEqual([]);

    // Switched off after the page was loaded: the refusal says the same.
    Object.assign(backend.saves, { load: true, publish: false });
    await page.getByTestId('look-discard').click();
    await page.reload();
    await expect(note).toHaveCount(0);
    await page.getByTestId('look-line').fill('My line');
    await page.getByTestId('look-save').click();
    await expect(note).toBeVisible();
    await expect(page.getByTestId('look-line')).toHaveValue('My line');
    expectListed(backend);
  });

  test('any other refusal stands next to the button, and the next try goes on', async ({ page }) => {
    const backend = await mockLook(page);
    await open(page);
    await page.route('**/team/publish', route => route.fulfill({ status: 503, contentType: 'application/json', body: JSON.stringify({ error: 'busy', message: 'The team data is busy.' }) }), { times: 1 });
    await page.getByTestId('look-save').click();
    await expect(page.getByTestId('look-problem')).toHaveText('The team was not saved. The team data is busy. Your draft is still here.');
    await page.getByTestId('look-save').click();
    await expect(page.getByTestId('look-state')).toHaveText('Saved for the whole team.');
    expect(publishes(backend)).toHaveLength(1);
  });

  test('an earlier version becomes a draft', async ({ page }) => {
    const backend = await mockLook(page);
    await open(page);
    await page.getByTestId('look-versions-open').click();
    const dialog = page.getByTestId('look-versions');
    await expect(dialog.getByRole('listitem')).toHaveCount(10);
    await expect(page.getByTestId('look-version-1')).toContainText('27 Dec 2026, 15:05');
    await expect(page.getByTestId('look-version-1')).toContainText('Robin · Toys');
    await store(page, 'versions-1440--light');
    await page.getByTestId('look-version-1').getByRole('button').click();
    await expect(dialog).toHaveCount(0);
    await expect(page.getByTestId('look-set-toys')).toHaveAttribute('aria-pressed', 'true');
    await expect(page.getByTestId('look-picture-name')).toHaveText('Sailboat, green');
    await expect(page.getByTestId('look-line')).toHaveValue('Line of 27 December, Rowan');
    await expect(page.getByTestId('look-alike')).toContainText('Rowan and Sam');
    await captureWhole(page, 'alike-1440--light');
    await expect(page.getByTestId('look-state')).toHaveText('Not saved yet.');
    expect(backend.writes).toEqual([]);
    await page.getByTestId('look-save').click();
    await expect(page.getByTestId('look-state')).toHaveText('Saved for the whole team.');
    expect(publishes(backend)).toHaveLength(1);
    expect(publishes(backend)[0].body!.definition.presentationStyle).toEqual({ set: 'toys' });

    await page.route('**/team/presentation/versions', route => route.fulfill({ status: 500, body: '' }), { times: 1 });
    await page.getByTestId('look-versions-open').click();
    await expect(dialog).toContainText('The earlier versions could not be read.');
    await page.getByTestId('look-versions-retry').click();
    await expect(dialog.getByRole('listitem')).toHaveCount(10);
    expectListed(backend);
  });

  test('"Try it" shows six answers next to each other and what the new tone leaves out', async ({ page }) => {
    const backend = await mockLook(page, { memberSettings: { 'TMI-4': { presentation: STORED } } });
    await open(page, '/#/apps/look-and-voice/PROJ-001/TMI-4');
    const tryIt = page.getByTestId('look-try');
    // The saved tone has nothing to compare with.
    await expect(tryIt).toBeDisabled();
    await expect(page.getByTestId('look-samples-same')).toBeVisible();
    await setSlider(page, 'warmth', 90);
    await expect(page.getByTestId('look-samples-same')).toHaveCount(0);

    let answer!: () => void;
    const answered = new Promise<void>(resolve => { answer = resolve; });
    await page.route('**/presentation/samples', async route => { await answered; await route.fallback(); }, { times: 1 });
    await tryIt.click();
    await expect(page.getByTestId('look-samples-asking')).toHaveText('Jordan is answering. This takes up to 60 seconds.');
    await tryIt.click({ force: true });
    answer();

    const rows = page.locator('[data-testid="look-samples"] article');
    await expect(rows).toHaveCount(3);
    for (const [at, sample] of SAMPLES.samples.entries()) {
      const row = page.getByTestId(`look-sample-${at}`);
      await expect(row.getByRole('heading', { name: sample.question })).toBeVisible();
      await expect(row.getByTestId('look-sample-current')).toContainText(`As today${sample.current.text}`);
      await expect(row.getByTestId('look-sample-draft')).toContainText(`New tone${sample.draft.text}`);
      await expect(row.getByTestId('look-sample-facts')).toHaveText(at === 0 ? /Check the facts\s*New tone leaves out: 3\./ : /^\s*Same facts\s*$/);
    }
    await expect(page.getByTestId('look-samples-tokens')).toHaveText('This try used 4,380 tokens.');
    expect(backend.tries, 'one request with the style text of the draft').toEqual([{
      path: '/api/workspaces/ws-default/team-members/TMI-4/presentation/samples',
      body: { voice: await page.getByTestId('look-style-text').textContent(), projectId: 'PROJ-001' },
    }]);
    expect(backend.writes, 'a try saves nothing').toEqual([]);

    // Another tone keeps the answers and says that they are older; another member does not show them.
    await setSlider(page, 'warmth', 10);
    await expect(page.getByTestId('look-samples-changed')).toHaveText('The style text has changed since this try.');
    await page.getByTestId('look-member-TMI-1').click();
    await expect(page.getByRole('heading', { name: 'How Rowan writes' })).toBeVisible();
    await expect(rows).toHaveCount(0);

    // A difference does not keep the Owner from saving.
    await page.getByTestId('look-save').click();
    await expect(page.getByTestId('look-state')).toHaveText('Saved for the whole team.');
    expectListed(backend);
  });

  test('a try that is refused or has no answer says why, and the next one goes on', async ({ page }) => {
    const backend = await mockLook(page);
    await open(page);
    const samples = page.getByTestId('look-samples');
    await page.route('**/presentation/samples', route => route.fulfill({ status: 409, contentType: 'application/json',
      body: JSON.stringify({ error: 'samples-running', message: 'Your last try is still running. Wait until it has ended.' }) }), { times: 1 });
    await page.getByTestId('look-try').click();
    await expect(page.getByTestId('look-samples-problem')).toHaveText('There are no answers. Your last try is still running. Wait until it has ended.');
    await expect(samples.locator('article')).toHaveCount(0);

    await page.route('**/presentation/samples', route => json(route, OVER_TIME), { times: 1 });
    await page.getByTestId('look-try').click();
    await expect(page.getByTestId('look-samples-problem')).toHaveCount(0);
    await expect(page.getByTestId('look-sample-1').getByTestId('look-sample-draft')).toContainText('No answer within 60 seconds.');
    await expect(page.getByTestId('look-sample-2').getByTestId('look-sample-draft')).toContainText('No answer. The model failed.');
    await expect(page.getByTestId('look-sample-2').getByTestId('look-sample-current')).toContainText('release 2.9');
    await expect(page.getByTestId('look-sample-2').getByTestId('look-sample-facts')).toHaveText(/Not compared/);
    await expect(page.getByTestId('look-samples-tokens')).toHaveText(OVER_TIME_TOKENS);
    await captureWhole(page, 'samples-failed-1440--light');

    await page.getByTestId('look-try').click();
    await expect(samples.getByText('Same facts')).toHaveCount(2);
    await expect(page.getByTestId('look-save')).toBeEnabled();
    expectListed(backend);
  });

  test('People has its own choices, and "All roles" shows the set for the whole catalogue', async ({ page }) => {
    const backend = await mockLook(page);
    await open(page);
    await expect(page.getByTestId('look-people')).toHaveCount(0);
    await page.getByTestId('look-set-people').click();
    const people = page.getByTestId('look-people');
    await expect(people.getByRole('combobox')).toHaveCount(3);
    for (const field of ['drawing', 'palette', 'background']) {
      const picture = await large(page);
      await page.getByTestId(`look-people-${field}`).selectOption({ index: 2 });
      await expect.poll(() => large(page), field).not.toBe(picture);
    }
    await page.getByTestId('look-all-roles').click();
    const roles = page.getByTestId('look-roles');
    await expect(roles).toContainText('All roles in the set People');
    await expect(roles.getByRole('listitem')).toHaveCount(16);
    await expect(page.getByTestId('look-role-chief-of-staff')).toContainText('Rowan');
    await expect(page.getByTestId('look-role-platform')).toContainText('No member');
    expect(await page.getByTestId('look-role-chief-of-staff').locator('img').getAttribute('src')).toBe(await large(page));
    await page.keyboard.press('Escape');
    await expect(roles).toHaveCount(0);

    await page.getByTestId('look-save').click();
    await expect(page.getByTestId('look-state')).toHaveText('Saved for the whole team.');
    expect(publishes(backend)[0].body!.definition.presentationStyle).toMatchObject({ set: 'people', people: { family: expect.any(String), palette: expect.any(String), background: expect.any(String) } });
    expectListed(backend);
  });

  test('works with the keyboard', async ({ page }) => {
    const backend = await mockLook(page);
    await open(page);
    await page.getByTestId('look-member-TMI-1').getByRole('radio').focus();
    await page.keyboard.press('ArrowRight');
    await expect(page).toHaveURL(/#\/apps\/look-and-voice\/PROJ-001\/TMI-2$/);
    const casey = page.getByTestId('look-member-TMI-2');
    await expect(casey.getByRole('radio')).toBeFocused();
    await expect(casey).toHaveCSS('outline-style', 'solid');
    await expect(page.getByRole('heading', { name: 'How Casey writes' })).toBeVisible();
    await page.keyboard.press('Tab');
    await expect(page.getByTestId('look-shuffle')).toBeFocused();
    await page.keyboard.press('Tab');
    await page.keyboard.press('Space');
    await expect(page.getByTestId('look-suggestion-1')).toBeChecked();
    const picture = await large(page);
    await page.keyboard.press('ArrowRight');
    await expect.poll(() => large(page)).not.toBe(picture);
    await expect(page.getByTestId('look-suggestion-2')).toBeFocused();
    const warmth = page.getByTestId('look-tone-warmth');
    await warmth.focus();
    await page.keyboard.press('Home');
    await expect(page.getByTestId('look-style-text')).toContainText('Tone: cool, direct.');
    await page.getByTestId('look-discard').focus();
    await page.keyboard.press('Tab');
    await expect(page.getByTestId('look-save')).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('look-state')).toHaveText('Saved for the whole team.');
    expect(publishes(backend)).toHaveLength(1);
  });

  test('a team without members, an unknown team and a failed answer each say so', async ({ page }) => {
    const backend = await mockLook(page);
    await page.goto('/#/apps/look-and-voice/ws-default');
    await expect(page.getByTestId('look-empty')).toContainText('This team has no members yet');
    await page.goto('/#/apps/look-and-voice/PROJ-404');
    await expect(page.getByTestId('look-unknown')).toContainText('This team does not exist');
    await page.route(`**${PROJECT}/load`, route => route.fulfill({ status: 500, body: '' }), { times: 1 });
    await page.getByTestId('look-team').selectOption({ label: 'Fixture Project' });
    await expect(page.getByTestId('look-error')).toContainText('The team could not be read');
    await page.getByTestId('look-reload').click();
    await expect(page.getByTestId('look-and-voice')).toBeVisible();
    expectListed(backend);
  });
});

test('a person who is not the Owner gets the message, and nothing is read', async ({ page }) => {
  const { traffic } = await mockLook(page);
  const user = { id: 'u-2', username: 'casey', displayName: 'Casey', role: 'operator', projects: ['PROJ-001'], disabled: false, mustChangePassword: false };
  for (const path of ['**/api/auth/status', '**/api/v1/studio/auth/status']) {
    await page.route(path, route => json(route, { profile: 'networked', bootstrapRequired: false, authenticated: true, user }));
  }
  await page.goto(START);
  await expect(page.getByTestId('look-owner-only')).toHaveText('Only the Owner can open this page');
  await expect(page.getByTestId('look-and-voice')).toHaveCount(0);
  await page.waitForLoadState('networkidle');
  expect(traffic.sent.filter(request => /\/projects|\/workspaces/.test(request.path))).toEqual([]);
});

for (const theme of ['light', 'dark'] as const) {
  for (const width of [1440, 390] as const) {
    test(`the whole page at ${width} px, ${theme}`, async ({ browser }) => {
      const context = await browser.newContext({ timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce',
        ...(width === 390 ? { viewport: PHONES[0], hasTouch: true, isMobile: true } : { viewport: { width, height: 900 } }) });
      const page = await context.newPage();
      await setTheme(page, theme);
      const backend = await mockLook(page);
      await open(page);
      for (const set of ['flowers', 'people']) {
        await page.getByTestId(`look-set-${set}`).click();
        await expect(page.getByTestId('look-people')).toHaveCount(set === 'people' ? 1 : 0);
        await expectNoHorizontalOverflow(page, `${set} at ${width} px`, MEMBERS);
        if (width === 390) await expectTouchTargets(page, set);
        await captureWhole(page, `${set}-${width}--${theme}`);
      }
      const row = page.locator(MEMBERS);
      expect(await row.evaluate(area => area.scrollWidth > area.clientWidth), 'only the row of a phone scrolls inside itself').toBe(width === 390);
      for (const dialog of ['all-roles', 'versions-open']) {
        await page.getByTestId(`look-${dialog}`).click();
        await expect(page.getByRole('dialog').getByRole('listitem').first()).toBeVisible();
        await expectNoHorizontalOverflow(page, `${dialog} at ${width} px`, MEMBERS);
        await store(page, `${dialog}-${width}--${theme}`);
        await page.keyboard.press('Escape');
      }
      expectListed(backend);
      await context.close();
    });

    test(`the answers of a try at ${width} px, ${theme}`, async ({ browser }) => {
      const context = await browser.newContext({ timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce',
        ...(width === 390 ? { viewport: PHONES[0], hasTouch: true, isMobile: true } : { viewport: { width, height: 900 } }) });
      const page = await context.newPage();
      await setTheme(page, theme);
      const backend = await mockLook(page);
      await open(page);
      let answer!: () => void;
      const answered = new Promise<void>(resolve => { answer = resolve; });
      await page.route('**/presentation/samples', async route => { await answered; await route.fallback(); }, { times: 1 });
      await page.getByTestId('look-try').click();
      await expect(page.getByTestId('look-samples-asking')).toBeVisible();
      await expectNoHorizontalOverflow(page, `a running try at ${width} px`, MEMBERS);
      await captureWhole(page, `samples-asking-${width}--${theme}`);
      answer();
      await expect(page.getByTestId('look-samples').locator('article')).toHaveCount(3);
      await expectNoHorizontalOverflow(page, `answers at ${width} px`, MEMBERS);
      if (width === 390) await expectTouchTargets(page, 'answers');
      await captureWhole(page, `samples-${width}--${theme}`);
      await captureAnswers(page, `complete-${width}--${theme}`);

      await page.route('**/presentation/samples', route => json(route, OVER_TIME), { times: 1 });
      await page.getByTestId('look-try').click();
      await expect(page.getByTestId('look-samples').getByText('Not compared')).toHaveCount(2);
      await expect(page.getByTestId('look-samples-tokens')).toHaveText(OVER_TIME_TOKENS);
      await expectNoHorizontalOverflow(page, `answers over the time limit at ${width} px`, MEMBERS);
      await captureAnswers(page, `over-time-${width}--${theme}`);
      expectListed(backend);
      await context.close();
    });

    test(`the general settings of the project lead to the page at ${width} px, ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await setTheme(page, theme);
      if (width === 390) await chooseFullStudio(page);
      await mockSetup(page);
      await page.goto('/#/projects/fixture-project/settings/general');
      const card = page.getByTestId('project-settings-team');
      await expect(card).toContainText('On, next run tomorrow, 07:00');
      await card.scrollIntoViewIfNeeded();
      await store(page, `settings-card-${width}--${theme}`);
      await expect(page.getByTestId('project-settings-look-and-voice')).toHaveAttribute('href', /#\/apps\/look-and-voice\/PROJ-001$/);
    });
  }
}
