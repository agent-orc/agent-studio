import { expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { createServer, type Server } from 'node:http';
import { mkdirSync, readFileSync, writeFileSync, existsSync, statSync } from 'node:fs';
import { dirname, extname, join, normalize, resolve } from 'node:path';
import { api } from './api';
import { createJob, getJob, moveJob } from './jobs';
import { setTheme, type Theme } from './theme';

/**
 * A delivered concept card on the isolated demo stack (AGT-5018): a concept card
 * in Human review with its own committed Dossier and a passing concept review,
 * shared by the Concept tab specs. `extraFiles` adds files below the Dossier
 * folder, such as the HTML mockups the AGT-5027 previews frame. `windowCards`
 * names the cards each option of the retention window starts (AGT-5556).
 */
export const PROJECT = 'Demo App';
const DESIGN = resolve(__dirname, '..', '..', '..', 'docs', 'design');

interface WatchPath { name: string; path: string; rootPath: string }
export interface Planted { jobId: string; key: string; watchPath: string; slug: string; title: string }

export async function openCard(page: Page, concept: Planted, theme: Theme): Promise<void> {
  // Init scripts also run in the sandboxed report frames, which have no storage.
  await page.addInitScript(value => { try { localStorage.setItem('atp.studio.theme', value); } catch { /* sandboxed frame */ } }, theme);
  await page.emulateMedia({ colorScheme: theme });
  await page.goto(`/#/tasks/${encodeURIComponent(concept.key)}/concept`);
  await setTheme(page, theme);
  const dismiss = page.getByTestId('crash-recovery-dismiss').first();
  if (await dismiss.isVisible().catch(() => false)) await dismiss.click({ force: true });
  await expect(page.getByTestId('concept-review-tab')).toBeVisible({ timeout: 30_000 });
}

/** A delivered concept card in Human review with its own placed, reviewed Dossier. */
export async function plantConcept(label: string, extraFiles: Readonly<Record<string, string>> = {},
  windowCards?: Readonly<Record<string, readonly string[]>>): Promise<Planted> {
  const watchPaths = await api<WatchPath[]>('/api/watch-paths');
  const wp = watchPaths.find(candidate => candidate.name === PROJECT) ?? watchPaths[0];
  const suffix = `${Date.now().toString(36)}${Math.floor(Math.random() * 1296).toString(36)}`;
  const title = `Concept review ${label} ${suffix}`;
  const created = await createJob({
    id: `e2e-concept-review-${label}-${suffix}`, title, watchPath: wp.path, targetState: '2-ready',
    mode: 'concept', requiresIntegration: false, fixture: false,
  });
  await expect.poll(async () => (await readCard(created.id, wp.path).catch(() => null))?.key ?? null,
    { timeout: 30_000 }).not.toBeNull();
  const key = (await readCard(created.id, wp.path)).key!;
  const slug = `concept-review-${label}-${suffix}`;
  writeDossier(resolve(process.env['PW_E2E_WORKSPACE']!, 'projects', 'demo-app'), slug, key, extraFiles, windowCards);

  await moveJob(created.id, wp.path, '5-human-review');
  const folder = (await getJob(created.id, wp.path)).folderPath;
  mkdirSync(join(folder, '.metadata'), { recursive: true });
  writeFileSync(join(folder, '.metadata', 'concept-workbench.json'), JSON.stringify({
    repoRelativeDirectory: `docs/${slug}`, repoRelativeEntrypoint: `docs/${slug}/index.html`,
    title: 'Export retention concept', publishedAt: new Date().toISOString(),
  }));
  writeFileSync(join(folder, 'steer-pending.json'), JSON.stringify({
    waitStartedAt: new Date().toISOString(), kind: 'concept-sight-review',
    question: 'Review the concept Dossier, then promote its implementation cards or finish with no implementation.',
  }));
  await api(`/api/tasks/${encodeURIComponent(created.id)}/concept-dossier?watchPath=${encodeURIComponent(wp.path)}`, {
    method: 'POST', body: JSON.stringify({ path: `docs/${slug}/index.html`, noDossierNeeded: false }),
  });
  await seedPassingConceptReview(created.id, wp.path);
  await expect.poll(async () => (await readCard(created.id, wp.path)).conceptReview ?? null,
    { timeout: 30_000 }).not.toBeNull();
  return { jobId: created.id, key, watchPath: wp.path, slug, title };
}

/** The card with the fields this spec reads beyond the shared Job shape. */
async function readCard(jobId: string, watchPath: string) {
  return await getJob(jobId, watchPath) as Awaited<ReturnType<typeof getJob>>
    & { key?: string | null; conceptReview?: { question: string | null } | null };
}

/** Acceptance needs a passing content verdict for the current brief, as the local review writes it. */
async function seedPassingConceptReview(jobId: string, watchPath: string): Promise<void> {
  const claim = await api<{ contentReview?: { currentBriefVersion?: string } }>(
    `/api/tasks/${encodeURIComponent(jobId)}/delivery-claim?watchPath=${encodeURIComponent(watchPath)}`);
  const briefVersion = claim.contentReview?.currentBriefVersion;
  if (!briefVersion) throw new Error('The delivery claim names no current brief version.');
  const folder = (await getJob(jobId, watchPath)).folderPath;
  writeFileSync(join(folder, 'content-review-context.json'), JSON.stringify({ briefVersion }));
  writeFileSync(join(folder, 'aspect-concept-fit.json'),
    JSON.stringify({ status: 'pass', summary: 'Fixture concept fit for the AGT-5018 concept review spec.' }));
}

function writeDossier(repository: string, slug: string, cardKey: string,
  extraFiles: Readonly<Record<string, string>>, windowCards?: Readonly<Record<string, readonly string[]>>): void {
  const directory = join(repository, 'docs', slug);
  mkdirSync(directory, { recursive: true });
  writeFileSync(join(directory, 'workbench.json'), JSON.stringify({
    schemaVersion: 1, id: slug, title: 'Export retention concept',
    summary: 'Choose the retention window for rendered exports and whether a customer gets proof of deletion.',
    entrypoint: 'index.html', status: 'decision-pending', phase: 'decision-ready',
    updatedAt: new Date().toISOString(), sourceTaskKeys: [cardKey], relatedTaskKeys: [],
    openDecisions: [
      {
        id: 'CR-D1', decisionId: 'window', title: 'Retention window',
        question: 'Which retention window becomes the default for rendered exports?',
        options: { 'window-7': '7 days', 'window-30': '30 days' }, recommended: 'window-30',
        recommendation: '30 days covers a full monthly reporting cycle.',
        rationale: 'Most customers download their exports once a month.', status: 'open',
        ...(windowCards ? { optionCards: windowCards } : {}),
      },
      {
        id: 'CR-D2', decisionId: 'proof', title: 'Deletion proof',
        question: 'Does a customer get proof that an expired export was deleted?',
        options: { 'proof-receipt': 'A deletion receipt per export', 'proof-none': 'No proof' },
        recommended: 'proof-receipt', recommendation: 'Send a deletion receipt per export.',
        rationale: 'A receipt answers the privacy question without a support ticket.', status: 'open',
      },
    ],
    implementationTasks: [{
      id: 'retention-window', title: 'Store the export retention window',
      promptMarkdown: 'Store the chosen export retention window as the project default and delete rendered exports older than it. Add one test that an export older than the window is gone.',
    }],
  }, null, 2) + '\n');
  writeFileSync(join(directory, 'index.html'), `<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"><title>Export retention concept</title>
<style>body{font-family:system-ui,sans-serif;max-width:60rem;margin:2rem auto;line-height:1.5}</style></head>
<body>
<h1>Export retention concept</h1>
<section data-concept-section="alternatives"><h2>Alternatives</h2>
<p>A rendered export is a copy of customer data with a lifetime. Seven days keeps the copy surface small, thirty days covers a monthly reporting cycle.</p>
<p>Ninety days covers a quarter but is the hardest window to justify without a proof of deletion.</p></section>
<section data-concept-section="recommendation"><h2>Recommendation</h2>
<p>Keep rendered exports for thirty days and send a deletion receipt per export.</p>
<section data-decision-id="window" data-decision-kind="single" data-decision-label="Retention window">
<h3>Which retention window becomes the default for rendered exports?</h3>
<label data-option-id="window-7"><input type="radio" name="window"> 7 days</label>
<label data-option-id="window-30"><input type="radio" name="window" checked> 30 days</label></section>
<section data-decision-id="proof" data-decision-kind="single" data-decision-label="Deletion proof">
<h3>Does a customer get proof that an expired export was deleted?</h3>
<label data-option-id="proof-receipt"><input type="radio" name="proof" checked> A deletion receipt per export</label>
<label data-option-id="proof-none"><input type="radio" name="proof"> No proof</label></section></section>
<section data-concept-section="evidence"><h2>Evidence</h2>
<p>Support answered fourteen deletion questions last quarter; each one needed a manual storage check.</p></section>
<section data-concept-section="open-decisions"><h2>Open decisions</h2>
<p>The retention window and the deletion proof are open for the owner.</p></section>
</body></html>
`);
  for (const [path, content] of Object.entries(extraFiles)) {
    const target = join(directory, path);
    mkdirSync(dirname(target), { recursive: true });
    writeFileSync(target, content);
  }
  execFileSync('git', ['-C', repository, 'add', '--', `docs/${slug}`], { encoding: 'utf8' });
  execFileSync('git', ['-C', repository, '-c', 'user.name=Concept Review Fixture', '-c', 'user.email=fixture@demo.invalid',
    'commit', '-q', '-m', `test: concept review fixture ${slug}`], { encoding: 'utf8' });
}

/**
 * Serves docs/design so the matching prototype view renders beside each capture.
 * Increment 2 loads its base files from `../prototype/`, which the design branch
 * does not carry; Increment 3 ships the same base files, so they are served from there.
 */
export async function servePrototypes(): Promise<{ server: Server; url: string }> {
  const types: Record<string, string> = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml' };
  const server = createServer((request, response) => {
    const path = decodeURIComponent((request.url ?? '/').split('?')[0]).replace(/^\/prototype\//, '/prototype-inc3/');
    const target = normalize(join(DESIGN, path));
    if (!target.startsWith(DESIGN) || !existsSync(target) || !statSync(target).isFile()) {
      response.writeHead(404).end();
      return;
    }
    response.writeHead(200, { 'content-type': types[extname(target)] ?? 'application/octet-stream' });
    response.end(readFileSync(target));
  });
  await new Promise<void>(done => server.listen(0, '127.0.0.1', () => done()));
  const address = server.address();
  const port = typeof address === 'object' && address ? address.port : 0;
  return { server, url: `http://127.0.0.1:${port}` };
}
