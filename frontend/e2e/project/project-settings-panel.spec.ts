import { test, expect, type Page } from '@playwright/test';
import * as fs from 'fs';
import * as path from 'path';
import { api } from '../helpers/api';
import { setTheme } from '../helpers/theme';

interface WatchPath { name: string; path: string }
const results = process.env.JOB_RESULTS_DIR || path.resolve(__dirname, '../../playwright-screenshots/project-settings-panel');
const titles = {
  overview: 'Overview', general: 'General', repository: 'Repository', agents: 'Agents and models',
  execution: 'Execution and quota', review: 'Review and integration', deploy: 'Deploy and notifications',
} as const;
type Topic = keyof typeof titles;
const topicKeys = Object.keys(titles) as Topic[];
const topics = [
  ['general', ['project-basics-card', 'project-settings-wiki-source', 'project-detail-workspace']],
  ['repository', ['project-basics-card', 'project-repository-card', 'project-integration-branch']],
  ['agents', ['project-settings-default-agent', 'project-settings-orchestrator', 'project-detail-orch-model']],
  ['execution', ['project-settings-usage-caps', 'project-settings-quota-wait']],
  ['review', ['project-detail-auto-commit', 'project-detail-testing-strategy']],
  ['deploy', ['url-preview-quick-setup']],
] as const;
const blocks = {
  general: ['app-project-basics-card', 'app-morning-round-speech-settings', 'app-daily-update-settings', 'app-project-detail'],
  repository: ['app-project-basics-card', 'app-project-repository-card'],
  agents: ['app-project-basics-card', 'app-project-cli-environment-section', 'app-autonomy-slider', 'app-project-detail', 'app-voice-conversation-settings'],
  execution: ['app-project-execution-definition', 'app-execution-assignment-card', 'app-parallel-execution-card', 'app-project-detail'],
  review: ['app-quality-studio-connection-settings', 'app-acceptance-rail-settings', 'app-green-deploy-release-settings', 'app-batch-settings', 'app-brief-check-settings-card', 'app-project-detail'],
  deploy: ['app-deploy-class-settings', 'app-incident-webhook-settings', 'app-workload-trust-settings', 'app-project-urls-panel'],
} as const;
let slug: string;
test.beforeAll(async () => {
  fs.mkdirSync(results, { recursive: true });
  const projects = await api<WatchPath[]>('/api/watch-paths');
  expect(projects.length).toBeGreaterThan(0);
  slug = projects[0].name.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '');
});

const section = (topic: Topic) => topic === 'overview' ? 'settings' : `settings/${topic}`;
const address = (topic: Topic) => new RegExp(`#/projects/[^/]+/${section(topic)}$`);

/** The new topic is on screen: its heading, and none of the topic before it. */
async function expectTopic(page: Page, topic: Topic) {
  await expect(page).toHaveURL(address(topic));
  await expect(page.getByTestId('project-settings-title')).toHaveText(titles[topic]);
  await expect(page.getByTestId('project-settings-panel').getByRole('heading', { level: 2, name: titles[topic], exact: true })).toHaveCount(1);
}

test('each tab opens its topic address with the earlier settings, and Back and reload keep the topic', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/#/projects/${slug}/settings`);
  await expectTopic(page, 'overview');
  const tabs = page.getByRole('tablist', { name: 'Project settings topics' }).getByRole('tab');
  await expect(tabs).toHaveText(Object.values(titles));
  await expect(page.getByRole('combobox', { name: 'Project settings topic' })).toBeHidden();
  for (const [topic, controls] of topics) {
    await page.getByRole('tab', { name: titles[topic], exact: true }).click();
    await expectTopic(page, topic);
    await expect(page.getByRole('tab', { name: titles[topic], exact: true })).toHaveAttribute('aria-selected', 'true');
    for (const id of controls) await expect(page.getByTestId(id)).toBeVisible();
    for (const selector of blocks[topic]) await expect(page.getByTestId('project-settings-panel').locator(selector)).not.toHaveCount(0);
  }
  await page.goBack();
  await expectTopic(page, 'review');
  await page.reload();
  await expectTopic(page, 'review');
  await expect(page.getByRole('tab', { name: titles.review, exact: true })).toHaveAttribute('aria-selected', 'true');
  await page.goto(`/#/projects/${slug}/settings-defaults`);
  await expect(page.getByTestId('project-settings-default-agent')).toBeVisible();
  await page.goto(`/#/projects/${slug}/settings-overrides`);
  await expect(page.getByTestId('project-detail-testing-strategy')).toBeVisible();
});

test('the topic field does the same on a phone', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto(`/#/projects/${slug}/settings`);
  await expectTopic(page, 'overview');
  await expect(page.getByRole('tab', { name: titles.repository, exact: true })).toBeHidden();
  const picker = page.getByRole('combobox', { name: 'Project settings topic' });
  for (const [topic, controls] of topics) {
    await picker.selectOption({ label: titles[topic] });
    await expectTopic(page, topic);
    await expect(picker).toHaveValue(section(topic));
    for (const id of controls) await expect(page.getByTestId(id)).toBeVisible();
  }
  await page.goBack();
  await expectTopic(page, 'review');
  await page.reload();
  await expectTopic(page, 'review');
  await expect(picker).toHaveValue('settings/review');
});

test('the tab strip scrolls inside the bar and reveals the active topic', async ({ page }) => {
  await page.setViewportSize({ width: 800, height: 900 });
  await page.goto(`/#/projects/${slug}/settings/deploy`);
  await expectTopic(page, 'deploy');
  await expect(page.getByRole('tab', { name: titles.deploy, exact: true })).toBeInViewport({ ratio: 1 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
});

for (const [key, topic, field] of [
  ['repository-url', 'repository', 'project-basics-repository-url'],
  ['project-name', 'general', 'project-basics-display-name'],
  ['short-code', 'general', 'project-basics-short-code'],
  ['project-workspace', 'general', 'project-basics-workspace'],
  ['integration-branch', 'repository', 'project-integration-branch-input'],
  ['commit-co-author', 'repository', 'project-commit-co-author-name'],
  ['execution-runner', 'execution', 'project-execution-host-select'],
] as const) {
  test(`a remedy link for ${key} focuses its field`, async ({ page }) => {
    await page.goto(`/#/projects/${slug}/settings/${topic}?field=${key}`);
    await expect(page.getByTestId('project-settings-title')).toHaveText(titles[topic]);
    await expect(page.locator(`[data-setting-key~="${key}"][aria-current="location"]`)).toBeInViewport();
    await expect(page.getByTestId(field)).toBeFocused();
  });
}

for (const [key, topic] of [['repository-visibility', 'repository'], ['repository-path', 'repository'],
  ['server-checkout', 'repository'], ['verify-definition', 'execution']] as const) {
  // These rows hold buttons only; focus on one of them would read as a choice.
  test(`a remedy link for ${key} focuses its row`, async ({ page }) => {
    await page.goto(`/#/projects/${slug}/settings/${topic}?field=${key}`);
    await expect(page.getByTestId('project-settings-title')).toHaveText(titles[topic]);
    const row = page.locator(`[data-setting-key~="${key}"]`).first();
    await expect(row).toBeFocused();
    await expect(row).toBeInViewport();
  });
}

test('inherited workspace values open their editing surfaces', async ({ page }) => {
  await page.goto(`/#/projects/${slug}/settings/agents`);
  await expect(page.getByTestId('project-settings-orchestrator-inherited')).toHaveText('Workspace default');
  await page.getByRole('button', { name: 'Edit in Workspace settings' }).click();
  await expect(page.getByTestId('workspace-orchestrator-defaults')).toBeVisible();
  await expect(page.getByTestId('workspace-orchestrator-model')).toBeVisible();
  await expect(page.getByTestId('workspace-orchestrator-autonomy')).toBeVisible();
});

for (const theme of ['light', 'dark'] as const) {
  for (const [width, height] of [[1440, 900], [1024, 768], [390, 844]] as const) {
    test(`settings topics at ${width} in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height });
      await page.goto(`/#/projects/${slug}/settings`);
      await expectTopic(page, 'overview');
      await setTheme(page, theme);
      for (const topic of topicKeys) {
        if (width < 768) await page.getByRole('combobox', { name: 'Project settings topic' }).selectOption(section(topic));
        else await page.getByRole('tab', { name: titles[topic], exact: true }).click();
        await expectTopic(page, topic);
        await page.waitForLoadState('networkidle');
        const wide = await page.getByTestId('project-settings-panel').evaluate(panel => {
          const right = panel.getBoundingClientRect().right;
          return [panel, ...panel.querySelectorAll<HTMLElement>('.setting-row, .setting-group')]
            .filter(element => element.scrollWidth > element.clientWidth + 1 || element.getBoundingClientRect().right > right + 1)
            .map(element => element.textContent?.trim().slice(0, 60));
        });
        expect(wide, `${topic} scrolls sideways at ${width}`).toEqual([]);
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
        if (width === 1024) continue;
        await page.screenshot({ path: path.join(results, `settings-${topic}-${theme}-${width}x${height}.png`) });
        // The whole topic, for the review of the rows below the fold.
        const panel = page.getByTestId('project-settings-panel');
        await page.setViewportSize({ width, height: 400 + await panel.evaluate(element => element.scrollHeight) });
        await panel.screenshot({ path: path.join(results, `settings-${topic}-${theme}-${width}-full.png`) });
        await page.setViewportSize({ width, height });
      }
    });
  }
}

test('default-agent link opens the global Workspace-settings home', async ({ page }) => {
  await page.goto(`/#/projects/${slug}/settings/agents`);
  await expect(page.getByTestId('project-settings-panel')).toBeVisible({ timeout: 10_000 });

  await page.getByTestId('project-settings-open-workspace').click();

  await expect(page.getByTestId('workspace-settings-inline')).toBeVisible();
  await expect(page.getByTestId('workspace-settings-models-panel')).toBeVisible();

  await page.screenshot({ path: path.join(results, '02-workspace-home.png'), fullPage: true });
});

test('usage-caps link opens the global usage-caps section', async ({ page }) => {
  await page.goto(`/#/projects/${slug}/settings/execution`);
  await expect(page.getByTestId('project-settings-panel')).toBeVisible({ timeout: 10_000 });

  await page.getByTestId('project-settings-open-caps').click();

  await expect(page.getByTestId('workspace-settings-inline')).toBeVisible();
  await expect(page.getByTestId('cli-admin-panel')).toBeVisible();

  await page.screenshot({ path: path.join(results, '03-usage-caps.png'), fullPage: true });
});

test('owner can configure and test a production incident webhook', async ({ page }) => {
  let destination = '';
  let tests = 0;
  await page.route(/\/api\/projects\/[^/]+\/incident-webhook(?:\/test)?$/, async route => {
    const request = route.request();
    if (request.url().endsWith('/test')) {
      tests++;
      await route.fulfill({ json: { delivered: true } });
      return;
    }
    if (request.method() === 'PUT') {
      const body = request.postDataJSON() as { url: string | null };
      destination = body.url ? 'hooks.example' : '';
    }
    await route.fulfill({ json: { configured: !!destination, destination } });
  });
  await page.goto(`/#/projects/${slug}/settings/deploy`);
  const settings = page.getByTestId('incident-webhook-settings');
  await expect(settings).toBeVisible();
  await settings.getByTestId('incident-webhook-url').fill('https://hooks.example/incident?token=secret');
  await settings.getByTestId('incident-webhook-save').click();
  await expect(settings).toContainText('Sending to hooks.example');
  await expect(settings).not.toContainText('token=secret');
  await settings.getByTestId('incident-webhook-test').click();
  await expect(settings).toContainText('Test message delivered.');
  expect(tests).toBe(1);
  await settings.screenshot({ path: path.join(results, '05-incident-webhook.png') });
});


test('Owner changes the deploy class, hold, quick changes with their limits and who releases the Beta', async ({ page }) => {
  let settings = { deployClass: 'K2', holdAutomatic: false, quickChanges: 'off', betaReleaseBy: 'owner', quickChangeGoal: 95, quickChangeHoldLine: 90 };
  const note = 'This application has no Beta. Declare one in the deploy settings.';
  const response = () => ({ ...settings, quickChangesNote: settings.quickChanges === 'off' ? null : note });
  await page.route(/\/api\/projects\/[^/]+\/deploy\/settings$/, async route => {
    if (route.request().method() === 'PUT') {
      settings = route.request().postDataJSON() as typeof settings;
      return route.fulfill({ json: response() });
    }
    await route.fulfill({ json: { ...response(), canEdit: true } });
  });
  await page.goto(`/#/projects/${slug}/settings/deploy`);
  const section = page.getByTestId('deploy-class-settings');
  await expect(section.getByLabel('Deploy class')).toHaveValue('K2');
  await section.getByLabel('Deploy class').selectOption('K1');
  await section.getByLabel('Hold releases').check();
  await expect(section.getByLabel('Quick changes', { exact: true })).toHaveValue('off');
  await expect(section.getByTestId('quick-changes-note')).toHaveCount(0);
  await section.getByLabel('Quick changes', { exact: true }).selectOption({ label: 'Beta only' });
  await section.getByLabel('Beta release by').selectOption({ label: 'Release manager' });
  await section.getByLabel('Goal for quick changes (percent)').fill('97');
  await section.getByLabel('Hold line for quick changes (percent)').fill('92');
  await section.getByRole('button', { name: 'Save deploy settings' }).click();
  await expect(section.getByRole('status')).toHaveText('Deploy settings saved.');
  expect(settings).toEqual({ deployClass: 'K1', holdAutomatic: true, quickChanges: 'beta', betaReleaseBy: 'release-manager',
    quickChangeGoal: 97, quickChangeHoldLine: 92 });
  await expect(section.getByTestId('quick-changes-note')).toHaveText(note);
  const dir = process.env.JOB_RESULTS_DIR ?? results;
  fs.mkdirSync(dir, { recursive: true });
  for (const [width, height] of [[1440, 900], [390, 1000]]) {
    await page.setViewportSize({ width, height });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      expect(await section.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(0);
      expect(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(0);
      await section.screenshot({ path: path.join(dir, `deploy-class-settings-${width}-${theme}.png`) });
    }
  }
});

test('unreadable deploy settings show why automatic deploys are held', async ({ page }) => {
  const reason = 'The deploy settings could not be read, so automatic deploys are held; the path of the unreadable file is in the server log.';
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => { if (message.type() === 'error') errors.push(`${message.location().url} ${message.text()}`); });
  // The isolated fixture has no Quality Studio binding.
  await page.route('**/api/integrations/quality-studio/status**', route => route.fulfill({ json: {
    state: 'unreachable', configured: false, owner: false, repositoryId: null,
  } }));
  let holdReason: string | null = null;
  await page.route(/\/api\/projects\/[^/]+\/deploy\/settings$/, route => route.fulfill({ json: {
    deployClass: 'K2', holdAutomatic: true, quickChanges: 'off', quickChangesNote: null, betaReleaseBy: 'owner',
    quickChangeGoal: 95, quickChangeHoldLine: 90, holdReason, canEdit: true,
  } }));
  await page.goto(`/#/projects/${slug}/settings/deploy`);
  const section = page.getByTestId('deploy-class-settings');
  const notice = page.getByTestId('deploy-hold-reason');
  const dir = path.join(results, 'deploy-settings');
  fs.mkdirSync(dir, { recursive: true });
  const capture = async (stage: string) => {
    for (const [width, height] of [[1440, 900], [390, 844]]) {
      await page.setViewportSize({ width, height });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        expect(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(0);
        await page.screenshot({ path: path.join(dir, `${stage}-${width}-${theme}.png`), animations: 'disabled' });
      }
    }
  };
  await expect(section.getByLabel('Hold releases')).toBeChecked();
  await expect(notice).toHaveCount(0);
  await capture('before');
  holdReason = reason;
  await page.reload();
  await expect(notice).toContainText(reason);
  await capture('after');
  expect(errors).toEqual([]);
});

test('Owner changes the automatic acceptance setting', async ({ page }) => {
  const pageErrors: string[] = [];
  const consoleErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  page.on('console', message => {
    if (message.type() === 'error') consoleErrors.push(`${message.location().url} ${message.text()}`);
  });
  // The isolated fixture has no Quality Studio binding. Render the normal
  // unavailable state without an unrelated missing-binding HTTP error.
  await page.route('**/api/integrations/quality-studio/status**', route => route.fulfill({ json: {
    state: 'unreachable', configured: false, owner: false, repositoryId: null,
  } }));
  let settings = { enabled: false, canEdit: true };
  let releaseSave: () => void = () => {};
  const waitForSave = new Promise<void>(resolve => { releaseSave = resolve; });
  await page.route(/\/api\/projects\/[^/]+\/acceptance-rail$/, async route => {
    if (route.request().method() === 'PUT') {
      await waitForSave;
      settings = { ...route.request().postDataJSON(), canEdit: true };
    }
    await route.fulfill({ json: settings });
  });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/#/projects/${slug}/settings/review`);
  const section = page.getByTestId('acceptance-rail-settings');
  const save = section.getByTestId('acceptance-rail-save');
  const toggle = section.getByRole('switch', { name: 'Accept finished cards automatically' });
  await expect(toggle).not.toBeChecked();
  await expect(section.getByRole('spinbutton')).toHaveCount(0);
  await toggle.check();
  const dir = process.env.JOB_RESULTS_DIR ?? results;
  fs.mkdirSync(dir, { recursive: true });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await setTheme(page, 'light');
  await save.click();
  try {
    await expect(save).toHaveAttribute('aria-busy', 'true');
    await expect(save).toBeDisabled();
    await expect(section.getByRole('switch')).toBeDisabled();
    expect(await save.evaluate(element => getComputedStyle(element, '::before').animationDuration)).toBe('0s');
    await section.screenshot({ path: path.join(dir, 'acceptance-rail-settings-pending.png'), animations: 'disabled' });
  } finally {
    releaseSave();
  }
  await expect(section.getByRole('status')).toHaveText('Acceptance rail settings saved.');
  await expect(save).toBeEnabled();
  expect(settings).toEqual({ enabled: true, canEdit: true });
  for (const [width, height] of [[1440, 900], [390, 844]]) {
    await page.setViewportSize({ width, height });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      expect(await section.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      const box = await section.boundingBox();
      expect(box!.x + box!.width).toBeLessThanOrEqual(width + 1);
      await section.screenshot({ path: path.join(dir, `acceptance-rail/after-${width}-${theme}.png`), animations: 'disabled' });
    }
  }
  settings = { ...settings, canEdit: false };
  const loaded = page.waitForResponse(response => response.url().endsWith('/acceptance-rail')
    && response.request().method() === 'GET');
  await page.reload();
  await loaded;
  await expect(section).toBeVisible();
  await expect(section.getByRole('switch')).toBeDisabled();
  await expect(section).toContainText('You need permission');
  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);
});

test('Owner switches the release after a green deploy on with a second factor', async ({ page }) => {
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  let setting = { enabled: false, canEdit: true };
  let verified = false;
  const writes: unknown[] = [];
  await page.route(/\/api\/(?:v1\/studio\/)?auth\/step-up$/, route => {
    verified = true;
    return route.fulfill({ json: { verified: true } });
  });
  await page.route(/\/api\/projects\/[^/]+\/green-deploy-release$/, async route => {
    if (route.request().method() === 'PUT') {
      writes.push(route.request().postDataJSON());
      if (!verified) return route.fulfill({ status: 403, json: { error: 'step-up-required' } });
      verified = false;
      setting = { ...route.request().postDataJSON(), canEdit: true };
    }
    await route.fulfill({ json: setting });
  });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/#/projects/${slug}/settings/review`);
  const section = page.getByTestId('green-deploy-release-settings');
  const toggle = section.getByRole('switch', { name: 'Release finished cards after a green deploy' });
  await expect(toggle).not.toBeChecked();
  await expect(section.getByTestId('green-deploy-release-save')).toBeDisabled();
  // Nothing to save must also look that way.
  await expect(section.getByTestId('green-deploy-release-save')).toHaveCSS('opacity', '0.5');
  // The setting stands next to the automatic acceptance.
  await expect(page.locator('app-acceptance-rail-settings + app-green-deploy-release-settings')).toHaveCount(1);
  fs.mkdirSync(results, { recursive: true });
  const capture = async (name: string) => {
    for (const [width, height] of [[1440, 900], [390, 844]]) {
      await page.setViewportSize({ width, height });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        expect(await section.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
        const box = await section.boundingBox();
        expect(box!.x + box!.width).toBeLessThanOrEqual(width + 1);
        await section.evaluate(element => element.scrollIntoView({ block: 'center' }));
        await page.screenshot({ path: path.join(results, `${name}-${width}-${theme}.png`), animations: 'disabled' });
      }
    }
    await page.setViewportSize({ width: 1440, height: 900 });
  };
  await capture('green-deploy-release-off');

  await toggle.check();
  await section.getByTestId('green-deploy-release-save').click();
  await expect(section).toContainText('Verify a second factor to save this change.');
  expect(setting.enabled).toBe(false);
  await capture('green-deploy-release-second-factor');
  await section.getByTestId('green-deploy-release-code').fill('123456');
  await section.getByRole('button', { name: 'Verify and save' }).click();
  await expect(section.getByRole('status')).toHaveText('Release setting saved.');
  await expect(toggle).toBeChecked();
  expect(writes).toEqual([{ enabled: true }, { enabled: true }]);
  await capture('green-deploy-release-on');

  setting = { ...setting, canEdit: false };
  await page.reload();
  await expect(toggle).toBeChecked();
  await expect(toggle).toBeDisabled();
  await expect(section.getByTestId('green-deploy-release-refusal')).toHaveText('Only the Owner can change this setting, with a verified second factor.');
  await expect(section.getByRole('button')).toHaveCount(0);
  expect(pageErrors).toEqual([]);
});

test('the voice conversation is off, says what goes to Google and is switched by the Owner', async ({ page }) => {
  let setting = { enabled: false, keyStored: false, canEdit: true };
  const writes: unknown[] = [];
  await page.route(/\/api\/projects\/[^/]+\/voice-conversation$/, async route => {
    if (route.request().method() === 'PUT') {
      writes.push(route.request().postDataJSON());
      setting = { ...setting, ...route.request().postDataJSON() };
    }
    await route.fulfill({ json: setting });
  });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/#/projects/${slug}/settings/agents`);
  const voice = page.getByTestId('voice-conversation-settings');
  const toggle = voice.getByRole('switch', { name: 'Voice conversation in the morning round' });
  await expect(toggle).not.toBeChecked();
  await expect(voice).toContainText('go to Google');
  await expect(voice.getByTestId('voice-conversation-save')).toBeDisabled();
  await toggle.check();
  await voice.getByTestId('voice-conversation-save').click();
  await expect(voice.getByRole('status')).toHaveText('Voice setting saved.');
  const noKey = voice.getByTestId('voice-conversation-no-key');
  await expect(noKey).toContainText('Store it in Settings, on the card Google Gemini.');
  await expect(noKey.getByRole('link', { name: 'Google Gemini' })).toHaveAttribute('href', '#/workspace/settings/gemini');
  expect(writes).toEqual([{ enabled: true }]);
  for (const [width, height] of [[1440, 900], [390, 844]]) {
    await page.setViewportSize({ width, height });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      expect(await voice.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      expect(await noKey.getByRole('link').evaluate(link => getComputedStyle(link).color), `link colour in ${theme}`)
        .not.toBe(await noKey.evaluate(text => getComputedStyle(text).color));
      await voice.evaluate(element => element.scrollIntoView({ block: 'center' }));
      if (width === 390) {
        for (const control of [toggle, voice.getByTestId('voice-conversation-save')]) {
          expect((await control.boundingBox())!.height).toBeGreaterThanOrEqual(44);
        }
      }
      await page.screenshot({ path: path.join(results, `voice-conversation-${width}-${theme}.png`), animations: 'disabled' });
    }
  }

  setting = { ...setting, canEdit: false };
  await page.reload();
  await expect(toggle).toBeDisabled();
  await expect(voice.getByTestId('voice-conversation-refusal')).toHaveText('Only the Owner can change this setting.');
  await expect(noKey).toContainText('The Owner can store it in Settings, on the card Google Gemini.');
  await expect(noKey.getByRole('link')).toHaveCount(0);
  await expect(voice.getByRole('button')).toHaveCount(0);
});

test('Owner switches the spoken morning round on and changes the monthly limit', async ({ page }) => {
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  let setting = { enabled: false, canEdit: true };
  let budget = { keyStored: false, month: '2026-12', monthlyLimitUsd: 5, usedUsd: 0.42, calculated: true };
  const writes: unknown[] = [];
  await page.route(/\/api\/projects\/[^/]+\/morning-round\/speech\/setting$/, async route => {
    if (route.request().method() === 'PUT') {
      writes.push(route.request().postDataJSON());
      setting = { ...setting, ...route.request().postDataJSON() };
    }
    await route.fulfill({ json: setting });
  });
  await page.route(/\/api\/workspace\/speech(\/limit)?$/, async route => {
    if (route.request().method() === 'PUT') {
      writes.push(route.request().postDataJSON());
      budget = { ...budget, ...route.request().postDataJSON() };
    }
    await route.fulfill({ json: budget });
  });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/#/projects/${slug}/settings/general`);
  const section = page.getByTestId('morning-round-speech-settings');
  const toggle = section.getByRole('switch', { name: 'Read the morning round aloud' });
  await expect(toggle).not.toBeChecked();
  await expect(section).toContainText('The texts of the round go to Google');
  await expect(section).toContainText('In the free tier Google may use the texts');
  await expect(section.getByRole('link', { name: 'Open secrets' })).toHaveAttribute('href', '#/workspace/settings/secrets');
  await expect(section.getByTestId('morning-round-speech-used'))
    .toHaveText('Used in December 2026: $0.42 of $5.00, calculated from the list price.');
  const capture = async (name: string) => {
    for (const [width, height] of [[1440, 900], [390, 844]]) {
      await page.setViewportSize({ width, height });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        expect(await section.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
        // Actions keep the width of their label on a phone too.
        for (const action of await section.locator('.btn').all()) expect((await action.boundingBox())!.width).toBeLessThan(200);
        await section.evaluate(element => element.scrollIntoView({ block: 'center' }));
        await page.screenshot({ path: path.join(results, `${name}-${width}-${theme}.png`), animations: 'disabled' });
      }
    }
    await page.setViewportSize({ width: 1440, height: 900 });
  };
  await capture('morning-round-speech-off');

  await toggle.check();
  await section.getByRole('button', { name: 'Save setting' }).click();
  await expect(section.getByRole('status')).toHaveText('Setting saved.');
  await section.getByRole('spinbutton', { name: 'Monthly limit in US dollars' }).fill('12.5');
  await section.getByRole('button', { name: 'Save limit' }).click();
  await expect(section.getByTestId('morning-round-speech-used')).toContainText('of $12.50');
  expect(writes).toEqual([{ enabled: true }, { monthlyLimitUsd: 12.5 }]);
  budget = { ...budget, keyStored: true };
  await page.reload();
  await expect(toggle).toBeChecked();
  await expect(section.getByTestId('morning-round-speech-no-key')).toHaveCount(0);
  await capture('morning-round-speech-on');

  setting = { ...setting, canEdit: false };
  await page.reload();
  await expect(toggle).toBeDisabled();
  await expect(section.getByRole('button')).toHaveCount(0);
  await expect(section.getByRole('spinbutton')).toHaveCount(0);
  expect(pageErrors).toEqual([]);
});

test('the daily update to listen to: the switch, where the script goes, and the time', async ({ page }) => {
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  let setting = { enabled: false, canEdit: true };
  let schedule = { time: '06:45', timeZone: 'Europe/Berlin', canEdit: true };
  const writes: unknown[] = [];
  await page.route('**/api/projects/*/daily-update/setting', route => {
    if (route.request().method() === 'PUT') {
      writes.push(route.request().postDataJSON());
      setting = { ...setting, ...route.request().postDataJSON() };
    }
    return route.fulfill({ json: setting });
  });
  await page.route('**/api/operator/daily-update/settings', route => {
    if (route.request().method() === 'PUT') {
      writes.push(route.request().postDataJSON());
      schedule = { ...schedule, ...route.request().postDataJSON() };
    }
    return route.fulfill({ json: schedule });
  });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/#/projects/${slug}/settings/general`);
  const section = page.getByTestId('daily-update-settings');
  const toggle = section.getByRole('switch', { name: 'Daily update to listen to' });
  await expect(toggle).not.toBeChecked();
  await expect(section).toContainText('its script goes to Google');
  await expect(section).toContainText('In the free tier Google may use the script');
  await toggle.check();
  await section.getByRole('button', { name: 'Save setting' }).click();
  await expect(section.getByRole('status')).toHaveText('Setting saved.');
  await section.getByLabel('Time of the daily update').fill('07:15');
  await section.getByRole('button', { name: 'Save time' }).click();
  await expect(section.getByRole('status')).toHaveText(['Setting saved.', 'Time saved.']);
  expect(writes).toEqual([{ enabled: true }, { time: '07:15' }]);
  for (const [width, height] of [[1440, 900], [390, 844]]) {
    await page.setViewportSize({ width, height });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      expect(await section.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      await section.evaluate(element => element.scrollIntoView({ block: 'center' }));
      await page.screenshot({ path: path.join(results, `daily-update-settings-${width}-${theme}.png`), animations: 'disabled' });
    }
  }
  setting = { ...setting, canEdit: false };
  await page.reload();
  await expect(toggle).toBeDisabled();
  await expect(section.getByRole('button')).toHaveCount(0);
  expect(pageErrors).toEqual([]);
});

test('workspace edits are reflected as inherited values on the project', async ({ page }) => {
  const workspaces = await api<{ id: string; displayName: string; projects: { displayName: string }[] }[]>('/api/v1/workspaces');
  const workspace = workspaces.find(ws => ws.projects.some(project =>
    project.displayName.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '') === slug))!;
  expect(workspace).toBeTruthy();
  let defaults = { defaultCliType: 'claude', defaultModel: '', defaultThinkingLevel: null as string | null };
  let orchestration = { orchestratorModel: null as string | null, orchestratorThinkingLevel: null, autonomyLevel: null as number | null,
    defaultOrchestratorModel: 'claude-sonnet-4-6', defaultAutonomyLevel: 2, autoApplyModelMigrations: true };
  const caps = { defaultCapPct: 95, caps: { codex: { Weekly: 85 } } };
  const now = new Date();
  await page.route('**/api/clients/*/defaults', route => {
    if (route.request().method() === 'PUT') defaults = { ...defaults, ...route.request().postDataJSON() };
    return route.fulfill({ json: defaults });
  });
  await page.route('**/api/cli/*/models*', route => {
    const codex = route.request().url().includes('/codex/');
    return route.fulfill({ json: { source: 'fixture', models: [{
      id: codex ? 'gpt-5.3-codex' : 'claude-sonnet-4-6',
      label: codex ? 'Codex model' : 'Sonnet', available: true, isDefault: true, multiplier: null, vendor: null,
    }] } });
  });
  await page.route('**/api/workspaces/*/settings', route => route.fulfill({ json: orchestration }));
  await page.route('**/api/workspaces/*/orchestrator-model', route => {
    orchestration = { ...orchestration, orchestratorModel: route.request().postDataJSON().model };
    return route.fulfill({ json: orchestration });
  });
  await page.route('**/api/workspaces/*/autonomy', route => {
    orchestration = { ...orchestration, autonomyLevel: route.request().postDataJSON().level };
    return route.fulfill({ json: orchestration });
  });
  await page.route('**/api/cli/quota', route => route.fulfill({ json: {
    at: now.toISOString(), ttlSeconds: 600, snapshots: [{ cliType: 'codex', fetchedAt: now.toISOString(), plan: 'Pro',
      source: 'fixture', error: null, windows: [{ label: 'Weekly', windowHours: 168, usedPct: 20,
        used: null, limit: null, unit: '%', resetAt: new Date(now.getTime() + 86400_000).toISOString() }] }],
  } }));
  await page.route('**/api/cli/quota/caps', route => {
    if (route.request().method() === 'PUT') caps.caps.codex.Weekly = route.request().postDataJSON().capPct;
    return route.fulfill({ json: caps });
  });

  await page.goto('/#/workspace/settings');
  await page.getByTestId('workspace-settings-rail-models').click();
  await page.getByTestId('workspace-default-agent').click();
  await page.getByTestId('workspace-default-agent-picker-cli-codex').click();
  await page.getByTestId('workspace-default-agent-picker-model-gpt-5.3-codex').click();
  await page.getByTestId('workspace-default-agent-picker-done').click();
  await expect.poll(() => defaults.defaultModel).toBe('gpt-5.3-codex');

  await page.goto('/#/workspace/settings/workspaces');
  const editor = page.getByTestId('workspace-orchestrator-defaults');
  await editor.getByRole('combobox').first().selectOption(workspace.id);
  await editor.getByTestId('workspace-orchestrator-model').selectOption('claude-sonnet-4-6');
  await expect.poll(() => orchestration.orchestratorModel).toBe('claude-sonnet-4-6');
  await editor.getByTestId('workspace-orchestrator-autonomy').selectOption('4');
  await expect.poll(() => orchestration.autonomyLevel).toBe(4);

  await page.goto('/#/workspace/settings/guardrails');
  const slider = page.getByRole('slider', { name: 'Cap percent for Codex Weekly' });
  await expect(slider).toHaveValue('85');
  await slider.press('ArrowRight');
  await expect.poll(() => caps.caps.codex.Weekly).toBe(86);

  await page.goto(`/#/projects/${slug}/settings/agents`);
  await expect(page.getByTestId('project-settings-default-agent-chip')).toHaveAttribute('data-model', 'gpt-5.3-codex');
  await expect(page.getByTestId('project-settings-orchestrator')).toContainText('claude-sonnet-4-6');
  await expect(page.getByTestId('project-settings-orchestrator')).toContainText('Autonomy: 4');
  await page.goto(`/#/projects/${slug}/settings/execution`);
  await expect(page.getByTestId('project-settings-caps-list')).toContainText('Weekly · 86%');
});
