import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { installOrchestratorChatBootstrap } from '../helpers/orchestrator-chat-bootstrap';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { setTheme } from '../helpers/theme';
import { connectStudio } from '../helpers/touch-target';
import { installStreamedTurnBridge } from '../helpers/streamed-chat-turns';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';

/**
 * CH-11: the side sheet composer takes images and text files. A picked PNG is
 * staged as a draft, uploaded through `/orchestrator-chat/attachments` on
 * send and rides in the body's `attachments`; a picked text file is stored at
 * once and becomes an explicit context chip with its token estimate. Refused
 * files name the file, the reason and the allowed types or the limit. After a
 * reload the stored image renders in the transcript. Every API route is
 * stubbed, so the spec runs in the mocked suite without a model.
 */

const PROJECT = 'attachment-fixture';
// A 160x90 checker PNG.
const PNG = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAKAAAABaCAIAAACwpMoFAAAA+klEQVR42u3bsQkAIAxFwSzjZI7tBrqDOIEWKSzCgf2Df2UwWl/pN+ZOP90/3TA0YEMDNjRgwIB1AesC1gUM2NCADQ3Y0IB1AesC1r0DG6t2FzBgQwM2NGDAgHUB6wLWBQzY0IANDdjQgHUB6wLWfQAby8Hf0IANDRgwYF3AuoB1AQM2NGBDAzY0YF3AuoB1AftdaCwHf0MDNjRgwIB1AesC1gUM2NCADQ3Y0IB1AesC1gXsd6GxHPwNDdjQgHUB6wLWBQzY0IANDdjQgAED1gWsC1gXsN+FxnLwNzRgQwPWBawLWBcwYEMDNjRgQwMGDFgXsC5gwIYu3T3sJ3WrGbSqjgAAAABJRU5ErkJggg==',
  'base64');

interface Turn {
  id: string;
  ts: string;
  role: 'user' | 'orchestrator';
  text: string;
  attachments?: { alt: string; relativePath: string }[];
}

interface SentBody {
  text: string;
  attachments?: { alt: string; relativePath: string }[];
  contextEnvelope?: { explicitReferences: { kind: string; reference: string }[] };
}

async function installTranscript(page: Page) {
  await installOrchestratorChatBootstrap(page, PROJECT);
  await stubMockedStudioSession(page, { projectName: PROJECT });
  // Sends are mutations: keep the hub connected so the offline guard lets them through.
  await connectStudio(page);
  await page.route('**/api/projects/*/milestones*', route => route.fulfill({ json: fixtureMilestoneList([]) }));
  for (const list of ['/api/v1/management/links', '/api/deploy/run-hosts', '/api/auth/runners',
    '/api/v1/management/device-logins', '/api/v1/management/provider-refusals?days=14',
    '/api/v1/management/claim-gate-events?days=14', '/api/v1/management/runner-infrastructure-failures',
    '/api/v1/management/remote-hosts/provider-auth', '/api/runner/project-chat/usage']) {
    await page.route(`**${list}`, route => route.fulfill({ json: [] }));
  }
  const turns: Turn[] = [];
  const sent: SentBody[] = [];
  const uploads: string[] = [];
  await page.route(/\/api\/runner\/[^?]+\/orchestrator-chat(?:\?.*)?$/, async route => {
    if (route.request().method() === 'POST') {
      const body = route.request().postDataJSON() as SentBody;
      sent.push(body);
      turns.push({ id: `u-${turns.length + 1}`, ts: '2026-12-21T09:01:00Z', role: 'user', text: body.text,
        attachments: body.attachments });
      const reply: Turn = { id: `reply-${turns.length + 1}`, ts: '2026-12-21T09:01:03Z', role: 'orchestrator',
        text: 'The screenshot shows the failing build badge; the notes list the same commit.' };
      turns.push(reply);
      await route.fulfill({ json: { project: PROJECT, reply } });
      return;
    }
    await route.fulfill({ json: { project: PROJECT, turns } });
  });
  await page.route(`**/api/runner/${PROJECT}/orchestrator-chat/attachments`, async route => {
    const name = /filename="([^"]+)"/.exec(route.request().postDataBuffer()?.toString('latin1') ?? '')?.[1] ?? 'file';
    uploads.push(name);
    const fileName = name.endsWith('.md') ? `t${uploads.length}-${name}` : `img-${uploads.length}.png`;
    await route.fulfill({ json: { fileName, relativePath: `chat-attachments/${fileName}`, url: '' } });
  });
  await page.route(/\/orchestrator-chat\/attachments\/[^/]+\.png$/, route =>
    route.fulfill({ status: 200, contentType: 'image/png', body: PNG }));
  await installStreamedTurnBridge(page);
  return { sent, uploads };
}

async function openSheet(page: Page) {
  const sheet = page.getByTestId('orch-side-sheet');
  if (!(await sheet.isVisible())) await page.getByTestId('orch-side-sheet-toggle').click();
  await expect(sheet).toBeVisible();
}

async function pick(page: Page, files: { name: string; mimeType: string; buffer: Buffer }[]) {
  const chooser = page.waitForEvent('filechooser');
  await page.getByTestId('chat-attach').click();
  await (await chooser).setFiles(files);
}

for (const theme of ['light', 'dark'] as const) {
  for (const width of [1440, 390]) {
    test(`attaches an image and a text file, refuses others, and shows the image after reload at ${width}px in ${theme}`,
      async ({ page }) => {
        await page.setViewportSize({ width, height: 900 });
        const { sent, uploads } = await installTranscript(page);
        const results = process.env.JOB_RESULTS_DIR ?? test.info().outputDir;
        mkdirSync(results, { recursive: true });

        await page.goto('/', { waitUntil: 'domcontentloaded' });
        await setTheme(page, theme);
        await openSheet(page);
        const sheet = page.getByTestId('orch-side-sheet');

        await pick(page, [
          { name: 'anim.gif', mimeType: 'image/gif', buffer: Buffer.from('GIF89a') },
          { name: 'huge.png', mimeType: 'image/png', buffer: Buffer.alloc(5 * 1024 * 1024 + 1) },
        ]);
        const refusal = sheet.locator('.chat__attachment-error');
        await expect(refusal).toContainText('anim.gif: this file type is not allowed. Attach PNG, JPEG or WebP images');
        await expect(refusal).toContainText('huge.png is larger than the 5 MB limit for images.');
        await sheet.screenshot({ path: resolve(results, `chat-attachments-refused-${width}-${theme}.png`) });
        expect(uploads).toEqual([]);

        await pick(page, [
          { name: 'shot.png', mimeType: 'image/png', buffer: PNG },
          { name: 'notes.md', mimeType: 'text/markdown', buffer: Buffer.from('# Build notes\nCommit 4f2a broke the badge.\n') },
        ]);
        await expect(refusal).toHaveCount(0);
        await expect(page.getByTestId('chat-drafts')).toContainText('shot.png');
        const chip = page.getByTestId('chat-context-attachment-chat-attachment:attachment-fixture:chat-attachments/t1-notes.md');
        await expect(chip).toContainText('notes.md · ~11');
        await sheet.screenshot({ path: resolve(results, `chat-attachments-staged-${width}-${theme}.png`) });

        await page.getByTestId('chat-input').fill('Why is the build badge red?');
        await page.getByTestId('chat-send').click();
        await expect.poll(() => sent.length).toBe(1);
        expect(uploads).toEqual(['notes.md', 'shot.png']);
        expect(sent[0].attachments).toEqual([{ alt: 'shot.png', relativePath: 'chat-attachments/img-2.png' }]);
        expect(sent[0].contextEnvelope?.explicitReferences).toEqual([
          expect.objectContaining({ kind: 'chat-attachment', reference: 'chat-attachments/t1-notes.md' }),
        ]);
        await expect(page.getByTestId('orchestrator-conversation')).toContainText('failing build badge');
        await expect(chip).toHaveCount(0);

        await page.reload({ waitUntil: 'domcontentloaded' });
        await setTheme(page, theme);
        await openSheet(page);
        const image = page.getByTestId('conversation-artifact-image-img');
        await expect(image).toHaveAttribute('src', /\/orchestrator-chat\/attachments\/img-2\.png$/);
        await expect.poll(() => image.evaluate(img => (img as HTMLImageElement).naturalWidth)).toBe(160);
        await sheet.screenshot({ path: resolve(results, `chat-attachments-transcript-${width}-${theme}.png`) });
      });
  }
}
