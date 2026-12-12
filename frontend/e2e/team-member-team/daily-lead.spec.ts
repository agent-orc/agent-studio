import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { contrastRatio } from '../helpers/contrast';
import { sampleColours, setTheme } from '../helpers/theme';

const workspace = { id: 'ws-daily', displayName: 'Daily workspace', sortOrder: 0, isDefault: true, projects: [] };
const date = '2026-11-28';
const scope = `workspace:${workspace.id}`;
const slug = `daily-lead-${date}`;
const issueId = `daily-${date}`;
const lead = {
  scope, slug, revision: 1, title: `Workspace daily brief · ${date}`,
  summary: 'Decisions taken, verified owner steps, and the day’s chronology.',
  teamMember: 'Workspace Magazine', teamMemberId: null, role: 'Daily brief', reference: `${scope}/${slug}@1`,
};
const release = '2026-11-28T06:00:00Z';
const body = [
  'Coverage: 2026-11-27 06:00:00Z through 2026-11-28 06:00:00Z.',
  '## Decisions taken',
  '- **Applied review routing.** At 22:55 UTC, the fleet operator switched reviews to Claude after a green smoke check. The next review started on the new route.',
  '## Owner steps',
  '- **Enroll coding-west.** Open [Access](#/workspace/settings/access), then choose New enrollment code in Runners. Only the Owner can issue it. Access lists the dedicated runner after enrollment.',
  '## Chronology',
  '- 23:40 UTC. The operator checked the review queue.',
].join('\n\n');
const issue = {
  id: issueId, workspaceId: workspace.id, kind: 'daily', masthead: 'Studio Daily',
  publishedAtUtc: release, periodStart: date, periodEnd: date, coverageLine: '1 team member reported · 1 item',
  articles: [lead], articleLead: lead.reference, citedArticles: [], leadParagraph: null,
  lead: { id: 'pit_slots', title: 'Review queue capacity', teamMember: 'Ops', role: 'Operations', importance: 70 },
  sideStories: [], decisionsNeeded: [], operationsWatch: [], sections: [], trends: [], corrections: [],
  colophon: [], editorSkipped: true, reviewMonth: null, monthlyReview: [],
};
const previousDate = '2026-11-27';
const previousIssue = {
  ...issue, id: `daily-${previousDate}`, masthead: 'Previous Studio Daily',
  periodStart: previousDate, periodEnd: previousDate, publishedAtUtc: '2026-11-27T06:00:00Z',
  articles: [], articleLead: null,
};
const resultDir = process.env.JOB_RESULTS_DIR ?? 'test-results/team-member-team';

for (const [device, viewport] of [
  ['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }],
] as const) {
  test(`daily lead and pinned reader in both themes on ${device}`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const reads: string[] = [];
    const writes: string[] = [];
    const pageErrors: string[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
      negotiateVersion: 1, connectionId: 'daily-mock', connectionToken: 'daily-mock',
      availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
    } }));
    await page.routeWebSocket('**/hubs/v1/studio**', socket => {
      socket.onMessage(message => {
        if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e');
      });
    });
    await page.route('**/api/**', route => {
      const url = new URL(route.request().url());
      const path = decodeURIComponent(url.pathname);
      const json = (payload: unknown) => route.fulfill({ json: payload });
      if (path === '/api/v1/studio/auth/status') {
        return json({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null });
      }
      if (path === '/api/usage/cockpit') return json({ workspaceId: workspace.id, clis: [], cost: null });
      if (path === '/api/cli/usage') return json({ at: release, sessions: [] });
      if (path.endsWith('/runner/status')) return json({ projects: {} });
      if (path.endsWith('/cli/quota')) return json({ at: release, ttlSeconds: 600, snapshots: [] });
      if (path.endsWith('/quota/admission')) return json({ workspaceId: workspace.id, projects: [],
        workspace: { status: 'ok', reason: null, overrideActive: false, codingAllowed: true, hostingAllowed: true } });
      if (path === '/api/v1/workspaces' || path === '/api/workspaces') return json([workspace]);
      if (path === `/api/workspaces/${workspace.id}/team-members/issues`) return json([issue, previousIssue]);
      if (path === `/api/workspaces/${workspace.id}/team-members`) return json({ teamMembers: [] });
      if (path === `/api/magazine/${scope}/${slug}`) {
        reads.push(url.searchParams.get('revision') ?? '');
        return json({
          ...lead, bodyFormat: 'markdown', body: url.searchParams.get('revision') === '1' ? body : '# Later edit',
          kind: 'decision-brief', currentRevision: 2, revisionAt: release, createdAt: release, updatedAt: release,
          author: { principal: 'Workspace Magazine' }, authors: [], sources: [], items: [],
        });
      }
      if (path === `/api/magazine/${scope}/${slug}/history`) return json({ revisions: [] });
      if (path === '/api/magazine') return json({ scope, articles: [lead] });
      if (route.request().method() !== 'GET' && /enroll|issues\/compose|attention\/(action|detail)/.test(path)) {
        writes.push(path);
      }
      if (path.endsWith('/board')) return json({ backlog: [], preparation: [], orchestratorPrep: [], ready: [],
        progress: [], failedPickup: [], codeNotComplete: [], review: [], autoReview: [], humanReview: [],
        escalated: [], completed: [], archive: [], gitStateAt: null, stale: false });
      if (path.startsWith('/api/tasks/archive')) return json({ items: [], total: 0, offset: 0, limit: 0 });
      return json(path.endsWith('/budget') ? {} : []);
    });
    const issueUrl = `/#/workspace/team/magazine?workspace=${workspace.id}&issue=${issueId}`;
    await page.goto(issueUrl, { waitUntil: 'domcontentloaded' });
    const daily = page.getByTestId('daily-lead');
    const order = async (container: typeof daily) => {
      const headings = await container.getByRole('heading', { name: /Decisions taken|Owner steps|Chronology/ }).allTextContents();
      expect(headings).toEqual(['Decisions taken', 'Owner steps', 'Chronology']);
      await expect(container.getByRole('link', { name: 'Access', exact: true })).toHaveAttribute('href', '#/workspace/settings/access');
    };
    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(daily.getByText('Applied review routing.')).toBeVisible();
      await order(daily);
      await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
      await expect(page.getByTestId('weekly-issue').getByRole('heading', { name: /Chronology|Other stories/ }))
        .toHaveText(['Chronology', 'Other stories']);
      const { color, bg } = await sampleColours(page, '#daily-lead-title a');
      expect(contrastRatio(color, bg)).toBeGreaterThanOrEqual(4.5);
      expect(await daily.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
      await page.screenshot({ path: join(resultDir, `daily-issue-${device}-${theme}.png`) });

      await daily.getByRole('link', { name: lead.title }).click();
      const reader = page.getByTestId('magazine-article');
      await expect(reader.getByText('Applied review routing.')).toBeVisible();
      await order(reader);
      await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
      await expect(reader).not.toContainText('Later edit');
      expect(await reader.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
      await page.screenshot({ path: join(resultDir, `daily-reader-${device}-${theme}.png`) });
      await page.getByRole('link', { name: /Back to issue/ }).click();
      await expect(daily.getByText('Applied review routing.')).toBeVisible();

      const archive = page.getByRole('navigation', { name: 'Issues', exact: true });
      await expect(archive.getByRole('button', { name: issue.id, exact: true })).toHaveAttribute('aria-current', 'page');
      const previous = archive.getByRole('button', { name: previousIssue.id, exact: true });
      await expect(previous).toBeVisible();
      await page.getByRole('region', { name: 'Issue archive' }).screenshot({
        path: join(resultDir, `daily-archive-${device}-${theme}.png`),
      });
      await previous.click();
      await expect(page.getByRole('heading', { name: previousIssue.masthead })).toBeVisible();
      await expect(previous).toHaveAttribute('aria-current', 'page');
      await archive.getByRole('button', { name: issue.id, exact: true }).click();
      await expect(daily.getByText('Applied review routing.')).toBeVisible();
    }
    expect(reads.length).toBeGreaterThanOrEqual(4);
    expect(new Set(reads)).toEqual(new Set(['1']));
    expect(writes).toEqual([]);
    expect(pageErrors).toEqual([]);
  });
}
