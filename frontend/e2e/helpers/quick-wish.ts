import { expect, test, type Page } from '@playwright/test';
import { join } from 'node:path';

async function preview(page: Page, width: number) {
  const view = await page.context().newPage();
  await view.setViewportSize({ width, height: width === 390 ? 844 : 960 });
  await view.setContent(`<style>body{margin:0;font:18px system-ui;color:#162636;background:#edf4f6}
    nav{padding:24px;text-align:right;background:white}main{margin:12vh 8vw}h1{font-size:clamp(36px,6vw,88px);line-height:1.04}
    button{background:#145e58;color:white;border:0;padding:16px 24px;font:inherit}</style>
    <nav>Routes &nbsp; &nbsp; Tickets</nav><main>North Shore Ferries<h1>Take the scenic route.</h1>
    <button>Plan a trip</button></main>`);
  const picture = await view.screenshot();
  await view.close();
  return picture;
}

export function quickWishFlow(width: 390 | 1440, open: (page: Page, theme: 'light' | 'dark', install: () => Promise<void>) => Promise<void>): void {
  for (const theme of ['light', 'dark'] as const) {
    test(`Right now at ${width} in ${theme}`, async ({ page }) => {
      test.setTimeout(75_000);
      const project = 'Website';
      const url = `/api/projects/${project}/deploy/quick-changes`;
      const title = 'Rename the booking button to “Plan a trip”';
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      page.on('console', message => {
        if (message.type() !== 'error') return;
        // The dark phone case drops the Undo reply on purpose.
        if (width === 390 && theme === 'dark' && undone && message.text().includes('net::ERR_FAILED')) return;
        errors.push(message.text());
      });
      await page.emulateMedia({ reducedMotion: 'reduce' });
      let stage = '';
      let server = false;
      let step: 'trial' | 'waiting' | 'restart' | null = null;
      let created = 0;
      let undone = 0;
      let reloaded = false;
      const date = new Date(await page.evaluate(() => Date.now()) - 257_000).toISOString();
      const card = { key: 'WEB-83', title, state: '2-ready', quick: { target: 'beta', at: date } };
      const newer = { ...card, key: 'WEB-84', title: 'Update the timetable', quick: { target: 'beta', at: new Date().toISOString() } };
      const record = () => ({
        server, job: step && { state: 'switching', step }, cardKey: card.key, target: server ? 'master' : 'beta',
        state: stage, states: [{ state: 'checking', atUtc: date }],
        reason: stage === 'taken-back' ? 'Undone by Alex' : null,
        check: { pictures: [{ name: 'wide.png', width: 1440 }, { name: 'phone.png', width: 390 }] },
        live: ['checking', 'check-green'].includes(stage) ? null : {
          atUtc: new Date(Date.parse(date) + 257_000).toISOString(), address: server ? null : 'https://beta.example.org',
        },
      });
      const wide = await preview(page, 1440);
      const phone = await preview(page, 390);
      await page.setViewportSize({ width, height: width === 390 ? 844 : 960 });
      let notify: (() => void) | undefined;
      await open(page, theme, async () => {
        await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
          negotiateVersion: 1, connectionId: 'wishes', connectionToken: 'wishes',
          availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
        } }));
        await page.routeWebSocket('**/hubs/v1/studio**', socket => {
          socket.onMessage(message => {
            if (typeof message === 'string' && message.includes('"protocol":"json"')) {
              socket.send('{}\u001e');
              notify = () => socket.send(JSON.stringify({ type: 1, target: 'quickChangeUpdated', arguments: [project] }) + '\u001e');
            }
          });
        });
        await page.route('**/api/operator/projects/brief', route => route.fulfill({ json: {
          workspaces: [], totals: [], projects: [{ id: 'SITE', name: project, workspace: 'web', stages: [], success: null }],
        } }));
        await page.route('**/deploy/quick-wishes', route => route.fulfill({ json: {
          project, targets: [{ target: 'beta' }, { target: 'master' }],
          cards: reloaded ? [newer, card] : stage ? [card] : [],
          changes: stage ? [{ record: record(), above: [] }] : [],
        } }));
        await page.route(`**${url}`, route => {
          expect(route.request().postDataJSON()).toEqual({ text: title, target: 'beta', requestId: expect.any(String) });
          created++;
          stage = 'checking';
          return route.fulfill({ json: card });
        });
        await page.route(`**${url}/WEB-83/pictures/*`, route => route.fulfill({
          contentType: 'image/png', body: route.request().url().endsWith('wide.png') ? wide : phone,
        }));
        await page.route(`**${url}/WEB-83/undo`, route => {
          expect(route.request().postDataJSON()).toEqual({ above: [] });
          undone++;
          stage = 'taken-back';
          // The host received the request, but the phone lost the response.
          return width === 390 && theme === 'dark' ? route.abort('failed') : route.fulfill({ json: record() });
        });
        await page.reload({ waitUntil: 'domcontentloaded' });
      });
      const wish = page.getByTestId('quick-wish');
      const capture = async (stage: string) => {
        expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
        expect(await wish.evaluate(node => node.scrollWidth - node.clientWidth)).toBeLessThanOrEqual(1);
        await page.screenshot({ path: join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'quick', `${stage}-${width}-${theme}.png`), animations: 'disabled' });
      };
      await wish.getByRole('textbox').fill(title);
      const send = wish.getByRole('button', { name: 'Right now' });
      if (width === 390) expect((await send.boundingBox())!.height).toBeGreaterThanOrEqual(44);
      await capture('form');
      await send.click();
      await expect(wish.getByText('Short check', { exact: true }).first()).toBeVisible();
      await expect(wish.getByText('WEB-83')).toBeVisible();
      await capture('check');
      await expect.poll(() => !!notify).toBe(true);
      stage = 'live';
      notify!();
      await expect(wish.getByRole('link', { name: 'Open Beta' })).toHaveAttribute('href', 'https://beta.example.org', { timeout: 4000 });
      await expect(wish.locator('time')).toHaveText('4:17');
      await expect(wish.getByRole('img')).toHaveCount(2);
      await wish.locator('img').evaluateAll(images => Promise.all(images.map(image => (image as HTMLImageElement).decode())));
      await capture('live');
      const warning = wish.getByText('Undo restarts Studio once more for about one minute.', { exact: true });
      await expect(warning).toHaveCount(0);
      server = true;
      stage = 'check-green';
      for (const [phase, label] of [['trial', 'Trial start'], ['waiting', 'Waiting for a quiet moment'], ['restart', 'Restart']] as const) {
        step = phase;
        notify!();
        await expect(wish.getByText(label, { exact: true })).toBeVisible();
        await expect(wish.getByText('Short check passed')).toHaveCount(0);
        await expect(wish.getByRole('listitem').filter({ hasText: 'Switch' })).toHaveAttribute('aria-current', 'step');
        await capture(phase);
      }
      step = null;
      stage = 'live';
      notify!();
      await expect(warning).toBeVisible();
      await expect(wish.getByRole('link', { name: 'Open Master' })).toHaveAttribute('href', '/');
      await expect(wish.getByRole('listitem').filter({ hasText: 'Live' })).toHaveAttribute('aria-current', 'step');
      const undo = wish.getByRole('button', { name: 'Undo', exact: true });
      const warningBounds = (await warning.boundingBox())!;
      const undoBounds = (await undo.boundingBox())!;
      if (width === 390) {
        expect(warningBounds.y + warningBounds.height).toBeLessThanOrEqual(undoBounds.y);
      } else {
        expect(warningBounds.x + warningBounds.width).toBeLessThanOrEqual(undoBounds.x);
        expect(warningBounds.y).toBeLessThan(undoBounds.y + undoBounds.height);
      }
      await capture('server');
      let questions = 0;
      page.removeAllListeners('dialog');
      page.on('dialog', async dialog => { questions++; expect(dialog.message()).toContain('Studio restarts once more'); await dialog.accept(); });
      if (width === 390) expect((await undo.boundingBox())!.height).toBeGreaterThanOrEqual(44);
      await undo.click();
      await expect(wish.getByText('Undone by Alex')).toBeVisible();
      expect([created, questions, undone]).toEqual([1, 1, 1]);
      reloaded = true;
      await page.reload({ waitUntil: 'domcontentloaded' });
      await expect(wish.getByText('WEB-84')).toBeVisible();
      await expect(wish.getByRole('link', { name: 'WEB-83' })).toBeVisible();
      await expect(wish.getByText('Taken back', { exact: true })).toBeVisible();
      await expect(wish.getByText('Undone by Alex')).toBeVisible();
      await expect(wish.getByRole('alert')).toHaveCount(0);
      await expect(undo).toHaveCount(0);
      await capture('after');
      expect(errors).toEqual([]);
    });
  }
}
