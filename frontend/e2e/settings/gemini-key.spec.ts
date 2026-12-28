import { randomUUID } from 'node:crypto';
import { expect, test, type Page } from '@playwright/test';
import { expectNoHorizontalOverflow, json, mockBackend, phoneCapture } from '../helpers/mobile-phone';
import { expectOnlyListedReads, expectTouchTargets, mockRound, openRound, secretsAnswer } from '../helpers/morning-round';
import { setTheme } from '../helpers/theme';
import { connectStudio } from '../helpers/touch-target';

/**
 * AGT-5605: Settings > Google Gemini stores, tests, replaces and removes the
 * one key of the workspace. The backend is mocked. Captures at 1440 and 390 px
 * in light and dark go to `JOB_RESULTS_DIR/gemini-key/`.
 */

const CARD = '/#/workspace/settings/gemini';
const NAME = 'gemini-api-key';
const store = phoneCapture('gemini-key');
const WIDTHS = [{ width: 1440, height: 900 }, { width: 390, height: 844 }];

/** The secret routes and the test route with one key; no answer holds its value. */
async function mockKey(page: Page) {
  const boot = await mockBackend(page);
  // Without the live connection Studio counts as offline and sends no change.
  await connectStudio(page);
  const state = { received: [] as string[], version: 0, lastUsedAt: null as string | null, result: 'ok', calls: [] as string[] };
  const record = () => ({
    reference: `secret://workspace/${NAME}`, scope: 'workspace', scopeKind: 'workspace', name: NAME, status: 'active',
    currentVersion: state.version, createdAt: '2026-12-01T09:00:00Z', createdBy: 'human:first.owner', updatedAt: '2026-12-28T09:00:00Z',
    updatedBy: 'human:first.owner', rotatedAt: null, rotatedBy: null, lastUsedAt: state.lastUsedAt, lastUsedBy: null, lastUsedPurpose: null,
    versions: [{ version: state.version, origin: 'put', active: true, createdAt: '2026-12-28T09:00:00Z', createdBy: 'human:first.owner',
      revokedAt: null, revokedBy: null, lastUsedAt: state.lastUsedAt }],
  });
  await page.route('**/api/secrets', route => json(route, { ...secretsAnswer(false), secrets: state.version ? [record()] : [] }));
  await page.route('**/api/secrets/workspace', route => {
    const body = route.request().postDataJSON() as { name: string; value: string };
    expect(body.name).toBe(NAME);
    state.calls.push('save');
    state.received.push(body.value);
    state.version++;
    state.lastUsedAt = null;
    return route.fulfill({ status: 201, contentType: 'application/json', body: JSON.stringify(record()) });
  });
  await page.route(`**/api/secrets/workspace/${NAME}`, route => {
    expect(route.request().method()).toBe('DELETE');
    state.calls.push('remove');
    state.version = 0;
    return route.fulfill({ status: 204 });
  });
  await page.route('**/api/workspace/gemini/test', route => {
    expect(route.request().method()).toBe('POST');
    expect(route.request().postData()).toBeNull();
    state.calls.push('test');
    state.lastUsedAt = '2026-12-28T10:30:00Z';
    return json(route, { result: state.result });
  });
  return { ...boot, state };
}

/** The same state at both widths in both themes. */
async function capture(page: Page, name: string): Promise<void> {
  for (const size of WIDTHS) {
    await page.setViewportSize(size);
    await expectNoHorizontalOverflow(page, `${name} at ${size.width} px`);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await store(page, `${name}-${size.width}--${theme}`);
    }
  }
  await page.setViewportSize(WIDTHS[0]);
}

test.use({ viewport: WIDTHS[0], timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce' });

test('the Owner saves, tests, replaces and removes the key, and never sees it again', async ({ page }) => {
  const { state, errors } = await mockKey(page);
  await page.goto(CARD, { waitUntil: 'domcontentloaded' });
  await expect(page.getByTestId('workspace-settings-rail-gemini')).toHaveAttribute('aria-current', 'page');
  const status = page.getByTestId('gemini-key-status');
  await expect(status).toContainText('Not stored');
  await expect(page.getByTestId('gemini-key-purpose')).toContainText('free tier');
  await expect(page.getByRole('link', { name: 'Get a key from Google AI Studio' })).toHaveAttribute('href', 'https://aistudio.google.com/apikey');
  const field = page.getByTestId('gemini-key-value');
  await expect(field).toHaveAttribute('type', 'password');
  await expect(field).toHaveAttribute('autocomplete', 'new-password');
  await capture(page, 'not-stored');

  const first = `value-${randomUUID()}`;
  await field.fill(first);
  await page.getByTestId('gemini-key-save').click();
  await expect(status).toContainText('Stored');
  await expect(page.getByTestId('gemini-key-facts')).toContainText('28 Dec 2026');
  await expect(page.getByTestId('gemini-key-facts')).toContainText('first.owner');
  await expect(page.getByTestId('gemini-key-facts')).toContainText('Never');

  for (const [result, words] of [['refused', 'refused'], ['quota', 'quota'], ['unreachable', 'did not answer'], ['ok', 'works']]) {
    state.result = result;
    await page.getByTestId('gemini-key-test').click();
    await expect(page.getByTestId('gemini-key-result')).toContainText(words);
    if (result === 'refused' || result === 'ok') await capture(page, `test-${result}`);
  }
  await expect(page.getByTestId('gemini-key-facts')).toContainText('11:30');

  await page.getByTestId('gemini-key-replace').click();
  await expect(field).toHaveValue('');
  await expect(field).toBeFocused();
  await capture(page, 'replace');
  const second = `value-${randomUUID()}`;
  await field.fill(second);
  await page.getByTestId('gemini-key-save').click();
  await expect(page.getByTestId('gemini-key-facts')).toContainText('Never');
  await page.getByTestId('gemini-key-replace').click();
  await expect(field).toHaveValue('');
  await page.getByTestId('gemini-key-cancel').click();
  await expect(page.getByTestId('gemini-key-replace')).toBeFocused();

  await page.getByTestId('gemini-key-remove').click();
  await expect(page.getByTestId('gemini-key-remove-cancel')).toBeFocused();
  await capture(page, 'remove');
  await page.keyboard.press('Escape');
  await expect(page.getByTestId('gemini-key-remove')).toBeFocused();
  await page.keyboard.press('Enter');
  expect(state.calls).not.toContain('remove');
  await page.getByTestId('gemini-key-remove-confirm').click();
  await expect(status).toContainText('Not stored');
  await expect(field).toHaveValue('');
  await expect(field).toBeFocused();

  expect(state.received).toEqual([first, second]);
  expect(state.calls).toEqual(['save', 'test', 'test', 'test', 'test', 'save', 'remove']);
  const html = await page.content();
  for (const value of state.received) expect(html).not.toContain(value);
  expect(errors).toEqual([]);
});

for (const size of WIDTHS) {
  test.describe(`the morning round at ${size.width} px`, () => {
    test.use({ viewport: size });

    test('leads to the card while no key is stored', async ({ page }) => {
      const traffic = await mockRound(page);
      await page.route('**/api/secrets', route => json(route, secretsAnswer(false)));
      await openRound(page);
      const link = page.getByTestId('gemini-key-link');
      await expect(link).toBeVisible();
      await expectNoHorizontalOverflow(page, 'the morning round');
      if (size.width === 390) await expectTouchTargets(page, 'the morning round');
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await store(page, `morning-round-${size.width}--${theme}`);
      }
      expectOnlyListedReads(traffic);
      await link.getByRole('link').click();
      await expect(page.getByTestId('gemini-key-card')).toBeVisible();
    });

    test('says nothing about the key when it is stored', async ({ page }) => {
      const answered = page.waitForResponse('**/api/secrets');
      await mockRound(page);
      await openRound(page);
      await answered;
      await expect(page.getByTestId('gemini-key-link')).toHaveCount(0);
    });
  });
}
