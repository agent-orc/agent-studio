import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { liveStructureFixture } from '../../src/app/features/structure/live/live-structure.fixtures';

const results = process.env['JOB_RESULTS_DIR'] ?? join(process.cwd(), 'test-results');
const round = process.env['PLACEMENT_CAPTURE_ROUND'] ?? 'final';
const cell = (work: string, state: string, reason: string, facts = {}) =>
  ({ work, state, reason, busy: null, free: null, loadPerCore: null, limit: null, slots: null, subject: null, runnerId: null, ...facts });

const november = {
  hosts: [
    {
      id: 'machine:main', name: 'agent-runner-01', taskServer: true, publicWeb: true,
      load: 143, cores: 12, cpu: 100, pressure: 'full',
      cells: [
        cell('coding', 'runs', 'slots-full', { busy: 14, free: 0 }),
        cell('review', 'waiting', 'claim-load', { busy: 0, free: 8, loadPerCore: 143 / 12, limit: 4 }),
        cell('gate', 'blocked', 'fixed-elsewhere'), cell('integration', 'special', 'studio-only'),
        cell('post-merge', 'runs', 'coding-fallback'), cell('one-shot', 'special', 'studio-only'),
      ],
    },
    {
      id: 'machine:kori', name: 'kori-docker', taskServer: false, publicWeb: false,
      load: null, cores: 24, cpu: 3, pressure: 'idle',
      cells: [
        cell('coding', 'blocked', 'role-missing'), cell('review', 'runs', 'eligible', { busy: 1, free: 9 }),
        cell('gate', 'runs', 'fixed-ssh', { slots: 5, busy: 1, free: 4 }), cell('integration', 'blocked', 'studio-only'),
        cell('post-merge', 'blocked', 'role-missing'), cell('one-shot', 'blocked', 'studio-only'),
      ],
    },
  ],
  projects: [{ id: 'studio', name: 'Agent Studio', location: 'coding-main' }],
  project: null,
  blocks: [
    ['pull-coding', 'in-use', 'executor:coding'], ['pull-review', 'in-use', 'executor:review'],
    ['pull-gate', 'off', 'RemoteGate:Transport / BatchGate:Execution', 'bridge'],
    ['pull-integration', 'unknown', 'integration-executor'], ['pull-post-merge', 'unknown', 'gate:post-merge'],
    ['pull-one-shot', 'off', 'Security:Profile'],
    ['host-agent', 'unknown', 'host-agent:adapter'], ['machine-budget', 'missing', 'AGT-4403 / AGT-4404'],
    ['work-container', 'off', 'RUNNER_WORK_CONTAINER_MODE', 'shadow'], ['gate-admission', 'off', 'TaskServer:GateAdmissionMode', 'slot'], ['job-access', 'off', 'TaskServer:AttemptCredentialCanaryEnabled'],
    ['account-access', 'unknown', 'Provider account bindings'], ['enroll', 'unknown', 'Runner enrollments'],
    ['drain', 'missing', 'AGT-4405'], ['load-placement', 'off', 'TaskServer:DynamicPlacementMode', 'shadow'],
  ].map(([id, state, source, mode]) => ({ id, state, source, mode: mode ?? null })),
  enrollOnHost: 'kori-docker', sshHost: 'kori-docker', unevenLoad: true,
};

test('November placement compares hosts, exposes the project pin and works in both languages and themes', async ({ browser }) => {
  test.setTimeout(240_000);
  mkdirSync(results, { recursive: true });
  for (const locale of ['en-US', 'de-DE']) {
    const context = await browser.newContext({ locale });
    const page = await context.newPage();
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
    await page.addInitScript(() => localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
      v: 1, tabs: [{ kind: 'structure' }], activeKey: 'structure',
    })));
    await page.route(/\/api\/v1\/operations\/structure(?:\?|$)/, route => route.fulfill({ json: liveStructureFixture }));
    await page.route('**/api/v1/operations/structure/library', route => route.fulfill({ json: { registries: [], consumers: [] } }));
    await page.route('**/api/v1/operations/structure/work-placement**', route => {
      const params = new URL(route.request().url()).searchParams;
      const project = params.get('project');
      const host = params.get('host') ?? 'machine:main';
      const kori = host === 'machine:kori';
      const blocks = november.blocks.map(block => {
        switch (block.id) {
          case 'pull-coding': return { ...block, state: kori ? 'unknown' : 'in-use' };
          case 'host-agent': return { ...block, delivered: true, state: kori ? 'in-use' : 'unknown',
            observation: kori ? 'gate-adapter-observed' : 'adapter-unreported' };
          case 'account-access': return { ...block, delivered: false, state: 'off', explanation: 'account-admission-unavailable',
            observation: kori ? 'account-binding-unreported' : 'account-binding-observed' };
          case 'enroll': return { ...block, delivered: true, observation: 'registration-observed' };
          case 'load-placement': return project ? { ...block, delivered: true, mode: 'canary', state: kori ? 'off' : 'in-use',
            explanation: kori ? 'placement-project-excluded' : 'placement-canary',
            observation: kori ? 'claim-unreported' : 'claim-placement-refused' }
            : { ...block, delivered: true, mode: 'on', explanation: 'placement-unsupported', observation: 'claim-unreported' };
          default: return block;
        }
      });
      const hosts = project ? [november.hosts[0], { ...november.hosts[1], cells: [
        cell('coding', 'blocked', 'project-pinned', { subject: 'coding-main' }), ...november.hosts[1].cells.slice(1),
      ] }] : november.hosts;
      return route.fulfill({ json: { ...november, project, host, blocks, hosts, enrollOnHost: project ? null : november.enrollOnHost } });
    });

    const german = locale === 'de-DE';
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto('/#/workspace/operations/structure?mode=classic', { waitUntil: 'domcontentloaded', timeout: 45_000 });
    await expect(page.getByRole('region', { name: 'Structure diagram' })).toBeVisible({ timeout: 30_000 });
    if (round === 'round1' && !german)
      await page.screenshot({ path: join(results, 'work-placement-before-machines.png') });
    const toggle = page.getByRole('button', { name: german ? 'Wo Arbeit läuft' : 'Where work runs', exact: true });
    await toggle.focus();
    await page.keyboard.press('Enter');
    const view = page.getByRole('region', { name: german ? 'Wo Arbeit läuft' : 'Where work runs' });
    await expect(view.getByRole('heading', { name: german ? 'Wo Arbeit läuft' : 'Where work runs' })).toBeFocused();
    await expect(view.getByText(german ? 'Last je Kern 11,92 · Grenze 4' : 'Load per core 11.92 · limit 4')).toBeVisible();
    await expect(view.getByText(german ? '14 belegt · 0 frei' : '14 busy · 0 free')).toBeVisible();
    await expect(view.getByText(german ? 'Gates gehen an dieses feste SSH-Ziel.' : 'Gates are sent to this fixed SSH target.')).toBeVisible();
    await expect(view.getByRole('link', { name: german ? 'Host-Anmeldung öffnen' : 'Open host enrollment' })).toHaveAttribute('href', /workspace\/settings\/environment/);
    if (!german) {
      const hosting = view.getByRole('combobox', { name: 'Host for readiness evidence' });
      const placement = view.getByRole('listitem').filter({ hasText: 'Coding placement by load' });
      const account = view.getByRole('listitem').filter({ hasText: 'Provider-account admission' });
      await expect(placement).toContainText('Configured mode on');
      await expect(placement).toContainText('Coding does not enforce dynamic placement in this mode.');
      await expect(placement).toContainText('Inactive');
      await expect(account).toContainText('A canonical provider account binding was observed for a connected role.');
      await expect(account).toContainText('Coding claims do not use account bindings for admission.');
      await view.getByRole('combobox', { name: 'Project' }).selectOption('studio');
      await expect(view.getByText('Project is pinned to coding-main.')).toBeVisible();
      await expect(placement).toContainText('Latest observed claim for this project was refused by dynamic placement.');
      await expect(placement).toContainText('In use');
      await placement.scrollIntoViewIfNeeded();
      await page.screenshot({ path: join(results, 'work-placement-named-canary.png') });
      await hosting.selectOption('machine:kori');
      await expect(placement).toContainText('No fresh coding claim evidence for this host and project.');
      await expect(view.getByText('A gate adapter under the host agent reported recently.')).toBeVisible();
      await expect(account).toContainText('No fresh canonical provider account binding.');
      await view.getByRole('combobox', { name: 'Project' }).selectOption('');
      await expect(view.getByText('Role not enrolled.').first()).toBeVisible();
      await expect(hosting).toHaveValue('machine:kori');
    }

    for (const width of german ? [390] : [1440, 390]) {
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      for (const theme of german ? ['light'] : ['light', 'dark']) {
        await page.evaluate(value => { document.documentElement.dataset['studioTheme'] = value; }, theme);
        expect(await view.evaluate(element => element.scrollWidth <= element.clientWidth + 1)).toBe(true);
        const table = view.getByRole('table');
        await expect(table.getByRole('row')).toHaveCount(7);
        await view.getByRole('heading', { level: 2 }).evaluate(element => element.scrollIntoView({ block: 'start' }));
        await page.screenshot({ path: join(results, `work-placement-${round}-${locale}-${width}-${theme}.png`) });
        if (round === 'final' && !german) {
          await view.getByRole('heading', { name: 'Work by host' }).evaluate(element => element.scrollIntoView({ block: 'start' }));
          await page.screenshot({ path: join(results, `work-placement-matrix-${width}-${theme}.png`) });
          if (width === 390) {
            await table.getByRole('rowheader', { name: 'Integration' }).evaluate(element => element.scrollIntoView({ block: 'start' }));
            await page.screenshot({ path: join(results, `work-placement-matrix-more-${width}-${theme}.png`) });
          }
          await view.getByRole('heading', { name: 'Toward any work on any host' }).evaluate(element => element.scrollIntoView({ block: 'start' }));
          await page.screenshot({ path: join(results, `work-placement-progress-${width}-${theme}.png`) });
          if (width === 390) {
            await view.getByText('Host-agent role adapters', { exact: true }).evaluate(element => element.scrollIntoView({ block: 'start' }));
            await page.screenshot({ path: join(results, `work-placement-adapter-${width}-${theme}.png`) });
          }
          await view.getByRole('heading', { name: 'Next owner action' }).scrollIntoViewIfNeeded();
          if (width === 390)
            await page.screenshot({ path: join(results, `work-placement-action-${width}-${theme}.png`) });
        }
      }
    }
    await page.getByRole('button', { name: german ? 'Maschinen' : 'Machines', exact: true }).click();
    await expect(page.getByRole('region', { name: 'Structure diagram' })).toBeVisible();
    expect(errors).toEqual([]);
    await context.close();
  }
});

test('the isolated Studio serves the work-placement read model', async ({ request }) => {
  const response = await request.get('/api/v1/operations/structure/work-placement');
  expect(response.ok()).toBe(true);
  const result = await response.json();
  expect(result.hosts.find((host: { taskServer: boolean }) => host.taskServer)?.cells).toHaveLength(6);
  expect(result.blocks).toContainEqual(expect.objectContaining({ id: 'work-container' }));
  const scoped = await request.get('/api/v1/operations/structure/work-placement', { params: { host: result.host } });
  expect(scoped.ok()).toBe(true);
  expect(await scoped.json()).toEqual(expect.objectContaining({ host: result.host, blocks: expect.arrayContaining([
    expect.objectContaining({ id: 'enroll', state: 'unknown', delivered: true }),
  ]) }));
});
