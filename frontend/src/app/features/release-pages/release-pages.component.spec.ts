import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ReleasePagesComponent } from './release-pages.component';
import { ReleasePagesService } from './services/release-pages.service';
import { changedPathHref, planHref, readReleaseRoute, releasePagesHref } from './release-page-links';
import { parseProjectHubRoute } from '../project-detail/state/project-hub-route';
import { ProductStateService } from '../../services/product-state.service';
import type { ProductStateEntry, ProductStateQuery, ProductStateResponse } from '../../models/product-state.model';
import type { ReleasePageView } from './release-pages.model';

const page = (state: ReleasePageView['changes']['state'] = 'ready'): ReleasePageView => ({
  release: { releaseId: 'r2', version: '2026.12.08.1', commitSha: 'b'.repeat(40), channel: 'default', createdAtUtc: '2026-12-08T09:00:00Z' },
  previous: { releaseId: 'r1', version: '2026.12.07.3', commitSha: 'a'.repeat(40), channel: 'default', createdAtUtc: '2026-12-07T09:00:00Z' },
  preview: false,
  liveIn: [{ environmentId: 'production', name: 'Production', kind: 'production', sinceUtc: '2026-12-08T11:00:00Z' }],
  plans: [
    { dossierPath: 'docs/basket/index.html', dossierId: 'basket', title: 'Basket', cards: [
      { key: 'SHOP-1', title: 'Add basket', note: 'Customers keep items in a basket.', maintenance: false, edited: true },
      { key: 'SHOP-2', title: 'Rename table', note: 'Rename table', maintenance: true, edited: false },
    ] },
    { dossierPath: null, dossierId: null, title: 'Without a plan', cards: [
      { key: 'SHOP-3', title: 'Faster search', note: 'Faster search', maintenance: false, edited: false },
    ] },
  ],
  changes: {
    state, reason: state === 'ready' ? null : 'Comparing the two release commits.',
    documents: state !== 'ready' ? [] : [
      { group: 'document', kind: 'guide', path: 'docs/operations/setup/start.md', status: 'added', oldPath: null, link: 'wiki', linkTarget: 'operations/setup/start.md' },
      { group: 'document', kind: 'current-state', path: 'docs/concepts/designated-topics/deploy.md', status: 'changed', oldPath: null, link: 'wiki', linkTarget: 'concepts/designated-topics/deploy.md' },
    ],
    instructions: state !== 'ready' ? [] : [
      { group: 'instruction', kind: 'skill', path: '.agents/skills/release/SKILL.md', status: 'changed', oldPath: null, link: 'none', linkTarget: null },
    ],
    teamMembers: state !== 'ready' ? [] : [{ id: 'historian', title: 'Historian', fromRevision: '2026.11.1', toRevision: '2026.12.1', status: 'changed' }],
  },
});

describe('release page links', () => {
  it('build and read the canonical release route, and accept the path form', () => {
    expect(releasePagesHref('PROJ-002', { version: '2026.12.08.1' })).toBe('#/projects/PROJ-002/releases?version=2026.12.08.1');
    expect(releasePagesHref('PROJ-002', { version: '2026.12.08.1', view: 'notes' }))
      .toBe('#/projects/PROJ-002/releases?version=2026.12.08.1&view=notes');
    expect(readReleaseRoute('#/projects/PROJ-002/releases?version=2026.12.08.1&view=notes'))
      .toEqual({ version: '2026.12.08.1', view: 'notes' });
    expect(readReleaseRoute('#/projects/PROJ-002/releases/2026.12.08.1')).toEqual({ version: '2026.12.08.1', view: 'release' });
    expect(readReleaseRoute('#/projects/PROJ-002/releases?view=changelog')).toEqual({ version: null, view: 'changelog' });
    expect(readReleaseRoute('#/projects/PROJ-002/releases')).toEqual({ version: null, view: 'list' });
    expect(readReleaseRoute('#/projects/PROJ-002/deploy?version=1')).toEqual({ version: null, view: 'list' });

    const hub = parseProjectHubRoute('#/projects/PROJ-002/releases/2026.12.08.1',
      [{ id: 'PROJ-002', displayName: 'Agent Studio' }]);
    expect(hub).toMatchObject({ section: 'releases', query: '?version=2026.12.08.1', legacySection: true });
  });

  it('link documents to the wiki, agent docs to Agent Docs, team members to the team page and plans to their Dossier', () => {
    expect(changedPathHref('PROJ-002', { link: 'wiki', linkTarget: 'operations/setup/start.md' }))
      .toBe('#/projects/PROJ-002/wiki?page=operations%2Fsetup%2Fstart.md');
    expect(changedPathHref('PROJ-002', { link: 'steering', linkTarget: null })).toBe('#/projects/PROJ-002/steering');
    expect(changedPathHref('PROJ-002', { link: 'team-member', linkTarget: 'historian' })).toBe('#/workspace/team/historian');
    expect(changedPathHref('PROJ-002', { link: 'none', linkTarget: null })).toBeNull();
    expect(planHref('PROJ-002', page().plans[0])).toBe('#/projects/PROJ-002/workbenches/basket');
    expect(planHref('PROJ-002', page().plans[1])).toBeNull();
  });
});

describe('ReleasePagesComponent', () => {
  afterEach(() => window.history.replaceState(null, '', window.location.pathname));

  /** The AGT-4785 answer for the paths asked, in request order. */
  function stateResponse(paths: readonly string[], entry: (path: string) => ProductStateEntry): ProductStateResponse {
    return { project: 'Agent Studio', availability: 'complete', detail: null, computedAtUtc: '2026-12-08T12:00:00Z',
      branch: 'develop', tip: 'c'.repeat(40), environments: [], releases: [], cards: [], documents: [], paths: paths.map(entry) };
  }

  function render(hash: string, service: Partial<Record<keyof ReleasePagesService, unknown>>,
    readStates: (project: string, query: ProductStateQuery) => unknown = () => of(stateResponse([], () => { throw new Error(); }))) {
    window.history.replaceState(null, '', window.location.pathname + hash);
    TestBed.configureTestingModule({ imports: [ReleasePagesComponent], providers: [
      { provide: ReleasePagesService, useValue: service },
      { provide: ProductStateService, useValue: { read: readStates } },
    ] });
    const fixture = TestBed.createComponent(ReleasePagesComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.componentRef.setInput('projectId', 'PROJ-002');
    fixture.detectChanges();
    return { fixture, host: fixture.nativeElement as HTMLElement };
  }

  it('shows cards by plan, documents by kind, instructions, team members and where the release is current', async () => {
    const pageRead = vi.fn(() => of(page()));
    const { fixture, host } = render('#/projects/PROJ-002/releases?version=2026.12.08.1', { page: pageRead });
    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(host.querySelectorAll('[data-testid="release-page-plan"]').length).toBe(2);
    });
    expect(pageRead).toHaveBeenCalledWith('Agent Studio', '2026.12.08.1');
    const figures = [...host.querySelectorAll('[data-testid="release-page-figures"] li')]
      .map(item => `${item.children[1].textContent} ${item.children[0].textContent}`);
    expect(figures).toEqual(['Cards 3', 'Plan groups 2', 'Documents 2', 'Instructions 1', 'Team members 1']);
    expect(host.querySelector('[data-testid="release-page-live"]')?.textContent).toContain('Production');
    expect([...host.querySelectorAll('[data-testid="release-page-plan"]')].map(plan => plan.getAttribute('data-plan')))
      .toEqual(['basket', 'Without a plan']);
    expect(host.querySelector('[data-testid="release-page-plan"] h3 a')?.getAttribute('href')).toBe('#/projects/PROJ-002/workbenches/basket');
    expect(host.querySelector('[data-testid="release-page-documents"] h3')?.textContent).toContain('Current state');
    const links = [...host.querySelectorAll<HTMLAnchorElement>('[data-testid="release-changed-path-link"]')].map(link => link.getAttribute('href'));
    expect(links).toContain('#/projects/PROJ-002/wiki?page=operations%2Fsetup%2Fstart.md');
    expect(host.querySelector('[data-testid="release-page-instructions"]')?.textContent).toContain('No Studio page');
    expect(host.querySelector('[data-testid="release-page-team-member"]')?.textContent).toContain('2026.11.1 to 2026.12.1');
    expect(host.querySelector('[data-testid="release-changed-path-product-state"]')).toBeNull();
  });

  it('badges every changed document, guide and instruction from one batched product state read', async () => {
    const production = { environmentId: 'production', name: 'Production', kind: 'production', planned: false };
    const release = { id: 'r2', version: '2026.12.08.1', commitSha: 'b'.repeat(40), createdAtUtc: '2026-12-08T09:00:00Z',
      productVersion: '0.9.6', productTag: 'v0.9.5', commitsAfterTag: 12 };
    const entries: Record<string, ProductStateEntry> = {
      'docs/operations/setup/start.md': { subject: 'docs/operations/setup/start.md', kind: 'file', state: 'live', release,
        changedAfterRelease: false, plannedNotDeployed: [],
        environments: [{ ...production, state: 'live', release, sinceUtc: '2026-12-08T11:00:00Z' }] },
      'docs/concepts/designated-topics/deploy.md': { subject: 'docs/concepts/designated-topics/deploy.md', kind: 'file',
        state: 'on-develop', release, changedAfterRelease: true, plannedNotDeployed: [],
        environments: [{ ...production, state: 'older', release, sinceUtc: '2026-12-08T11:00:00Z' }],
        lastChange: { sha: 'd'.repeat(40), atUtc: '2026-12-08T15:00:00Z' } },
      '.agents/skills/release/SKILL.md': { subject: '.agents/skills/release/SKILL.md', kind: 'file', state: 'released',
        release, changedAfterRelease: false, plannedNotDeployed: [], environments: [{ ...production, state: 'not-deployed' }] },
    };
    const readStates = vi.fn((_project: string, query: ProductStateQuery) =>
      of(stateResponse(query.paths ?? [], path => entries[path])));
    const { fixture, host } = render('#/projects/PROJ-002/releases?version=2026.12.08.1', { page: () => of(page()) }, readStates);
    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(host.querySelectorAll('[data-testid="release-changed-path-product-state"]').length).toBe(3);
    });

    expect(readStates).toHaveBeenCalledTimes(1);
    expect(readStates).toHaveBeenCalledWith('Agent Studio', { paths: [
      'docs/operations/setup/start.md', 'docs/concepts/designated-topics/deploy.md', '.agents/skills/release/SKILL.md'] });
    const badge = (path: string) => [...host.querySelectorAll('[data-testid="release-changed-path"]')]
      .find(row => row.textContent?.includes(path))?.querySelector('[data-product-state]');
    expect(badge('docs/operations/setup/start.md')?.textContent).toContain('Live on Production · 0.9.6');
    expect(badge('docs/concepts/designated-topics/deploy.md')?.getAttribute('data-changed-after-release')).toBe('true');
    expect(badge('docs/concepts/designated-topics/deploy.md')?.textContent).toContain('Changed on develop, not released');
    expect(badge('.agents/skills/release/SKILL.md')?.textContent).toContain('Released · 0.9.6');
  });

  it('asks no product state for removed paths and keeps rows without a badge when the read fails', async () => {
    const removed = page();
    removed.changes.documents = removed.changes.documents.map(change => ({ ...change, status: 'removed' as const }));
    const readStates = vi.fn((_project: string, _query: ProductStateQuery) => throwError(() => new Error('offline')));
    const { fixture, host } = render('#/projects/PROJ-002/releases?version=2026.12.08.1', { page: () => of(removed) }, readStates);
    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(host.querySelectorAll('[data-testid="release-changed-path"]').length).toBe(3);
    });
    expect(readStates).toHaveBeenCalledWith('Agent Studio', { paths: ['.agents/skills/release/SKILL.md'] });
    expect(host.querySelector('[data-testid="release-changed-path-product-state"]')).toBeNull();
  });

  it('says the comparison is running and reads the page again until it is ready', async () => {
    vi.useFakeTimers();
    try {
      const answers = [page('pending'), page('ready')];
      const pageRead = vi.fn(() => of(answers.shift() ?? page('ready')));
      const { fixture, host } = render('#/projects/PROJ-002/releases?version=2026.12.08.1', { page: pageRead });
      fixture.detectChanges();
      expect(host.querySelector('[data-testid="release-page-changes-pending"]')).not.toBeNull();
      await vi.advanceTimersByTimeAsync(3000);
      fixture.detectChanges();
      expect(pageRead).toHaveBeenCalledTimes(2);
      expect(host.querySelector('[data-testid="release-page-documents"]')).not.toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it('shows the generated notes and changelog section, and the project changelog', async () => {
    const section = { releaseId: 'r2', version: '2026.12.08.1', changesState: 'ready', reason: null,
      markdown: '## [2026.12.08.1] - 2026-12-08\n\n- Customers keep items in a basket. (SHOP-1)\n' };
    const { fixture, host } = render('#/projects/PROJ-002/releases?version=2026.12.08.1&view=notes',
      { page: () => of(page()), changelogSection: () => of(section) });
    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(host.querySelector('[data-testid="release-page-section-markdown"]')?.textContent).toContain('Customers keep items');
    });
    const notes = host.querySelector('[data-testid="release-page-notes"]')!.textContent!;
    expect(notes).toContain('Customers keep items in a basket.');
    expect(notes).toContain('Maintenance');
    TestBed.resetTestingModule();

    const changelog = render('#/projects/PROJ-002/releases?view=changelog',
      { changelogFile: () => of({ path: 'CHANGELOG.md', content: '# Changelog\n\n## [0.9.5] - 2026-10-04\n' }) });
    await vi.waitFor(() => {
      changelog.fixture.detectChanges();
      expect(changelog.host.querySelector('[data-testid="release-pages-changelog"]')?.textContent).toContain('0.9.5');
    });
  });
});
