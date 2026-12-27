import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { afterEach, describe, expect, it } from 'vitest';
import type { GroupedJobs, RegistryWorkspaceListItem, TaskInfo } from '../../../models/task.model';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { TaskService } from '../../../services/task.service';
import { WorkspaceScopeService } from '../../../services/workspace-scope.service';
import { WorkOverviewComponent } from './work-overview';

function card(projectName: string, state: string, id: string, enteredLaneAt = new Date().toISOString()): TaskInfo {
  return { id, key: id, taskKey: `${projectName}::${id}`, title: `Title ${id}`, state, projectName, enteredLaneAt,
    lastActivity: enteredLaneAt, model: null, cliType: null } as TaskInfo;
}

const GROUPED: GroupedJobs = {
  backlog: [card('Alpha', '0-backlog', 'A-1')], preparation: [card('Beta', '1-preparation', 'B-1')], orchestratorPrep: [],
  ready: [card('Alpha', '2-ready', 'A-2'), card('Beta', '2-ready', 'B-2')], progress: [card('Alpha', '3-progress', 'A-3')],
  failedPickup: [], codeNotComplete: [], autoReview: [card('Beta', '4-auto-review', 'B-3')],
  humanReview: [card('Alpha', '5-human-review', 'A-4'), card('Beta', '5-human-review', 'B-4', '2026-01-01T00:00:00Z')],
  escalated: [card('Beta', '5e-escalated', 'B-5')], review: [], completed: [card('Alpha', '6-completed', 'A-5')], archive: [],
};

function text(root: HTMLElement, testid: string): string {
  return root.querySelector(`[data-testid="${testid}"]`)?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
}

function numbers(root: HTMLElement, selector: string): number[] {
  return [...root.querySelectorAll(selector)].map(node => Number(node.textContent?.trim()));
}

describe('WorkOverviewComponent (AGT-5020)', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify({ ignoreCancelled: true }));

  async function render(prepare?: () => void, board: 'pending' | 'loaded' | 'failed' = 'loaded',
    inputs: Record<string, unknown> = {}): Promise<HTMLElement> {
    await TestBed.configureTestingModule({
      imports: [WorkOverviewComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const tasks = TestBed.inject(TaskService);
    tasks.grouped.set(GROUPED);
    if (board === 'loaded') tasks.boardRead.succeed();
    if (board === 'failed') tasks.boardRead.fail();
    TestBed.inject(ProjectLookupService).setWorkspaces([]);
    prepare?.();
    const fixture = TestBed.createComponent(WorkOverviewComponent);
    for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
    fixture.detectChanges();
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    for (const request of http.match(() => true)) request.flush([]);
    fixture.detectChanges();
    await fixture.whenStable();
    return fixture.nativeElement as HTMLElement;
  }

  it('shows the open total as Plan + Run + Decide and the needs-you tiles from the board', async () => {
    const root = await render();

    expect(text(root, 'work-overview-open-sum')).toContain('Plan 4 + Run 2 + Decide 3 = 9');
    expect(text(root, 'work-tile-escalated-value')).toBe('1');
    expect(text(root, 'work-tile-human-review-value')).toBe('2');
    expect(text(root, 'work-tile-human-review')).toContain('Oldest B-4');
  });

  it('says in plain words why the oldest cards wait (AGT-5405)', async () => {
    const root = await render(() => {
      const escalated = { ...card('Beta', '5e-escalated', 'B-5'), plainReason: 'The host is gone.',
        parkedBlocker: { blockerType: 'environmental', reason: '[environmental] The host is gone.' } } as TaskInfo;
      const review = { ...card('Beta', '5-human-review', 'B-4', '2026-01-01T00:00:00Z'), shortVersion: 'A server is back in one hour.' };
      TestBed.inject(TaskService).grouped.set({ ...GROUPED, escalated: [escalated], humanReview: [review] });
    });

    expect(text(root, 'work-tile-escalated')).toContain('The host is gone.');
    expect(text(root, 'work-tile-escalated')).not.toContain('[environmental]');
    expect(text(root, 'work-tile-human-review')).toContain('A server is back in one hour.');
    // The control stands beside the tile link, not inside it.
    const toggles = [...root.querySelectorAll('[data-testid="work-overview-needs"] button')];
    expect(toggles.map(toggle => toggle.textContent?.trim())).toEqual(['Technical details']);
    expect(toggles[0].closest('a')).toBeNull();
  });

  it('prefers the text of the attention list, which names what the acceptance needs (AGT-5405)', async () => {
    const plainReason = 'A server is back in one hour. The work is not merged yet.';
    const root = await render(undefined, 'loaded', { attention: [
      { type: 'human-review.ready', project: 'Alpha', cardKey: 'B-4', reason: 'Other project.' },
      { type: 'human-review.ready', project: 'Beta', cardKey: 'B-4', reason: 'Needs human review.', plainReason },
    ] });

    expect(text(root, 'work-tile-human-review')).toContain(plainReason);
    expect(text(root, 'work-tile-human-review')).not.toContain('Needs human review.');
  });

  it('shows skeletons instead of zeros before the board answered (AGT-5403)', async () => {
    const root = await render(undefined, 'pending');

    for (const place of ['work-overview-meta', 'work-tile-escalated', 'work-tile-human-review', 'work-overview-open-sum',
      'work-overview-running', 'work-overview-completed', 'work-overview-projects']) {
      expect(root.querySelector(`[data-testid="${place}"] [data-testid="first-load-skeleton"]`), place).not.toBeNull();
      expect(text(root, place), place).not.toMatch(/(^|\s)0(\s|$)/);
    }
    expect(root.textContent).not.toContain('Nothing runs right now');
    expect(root.textContent).not.toContain('Nothing escalated');
  });

  it('says that a failed board is not available, and the tile is no link around its button (AGT-5403)', async () => {
    const root = await render(undefined, 'failed');

    const tile = root.querySelector('[data-testid="work-tile-escalated"]')!;
    expect(text(root, 'work-tile-escalated')).toMatch(/Not available\s*Try again/);
    expect(tile.hasAttribute('href')).toBe(false);
    expect(root.textContent).not.toContain('Nothing runs right now');
  });

  it('draws the sum bar legend with counts that add up to the open total (R3)', async () => {
    const root = await render();

    const legend = numbers(root, '[data-testid="work-sum-legend-count"]');
    expect(legend.reduce((sum, value) => sum + value, 0)).toBe(9);
    expect(root.querySelectorAll('[data-testid="work-overview-running-row"]')).toHaveLength(2);
    expect(text(root, 'work-overview-running')).toContain('= 2');
  });

  it('makes the projects total row the column sum of its rows (R3)', async () => {
    const root = await render();

    const rows = numbers(root, '[data-testid="work-project-open-count"]');
    expect(rows).toEqual([4, 5]);
    expect(Number(text(root, 'work-project-total-open'))).toBe(9);
    for (const group of ['plan', 'run', 'decide']) {
      const cells = numbers(root, `[data-testid="work-project-group"][data-group="${group}"]`);
      const total = root.querySelector(`[data-testid="work-project-total-group"][data-group="${group}"]`);
      expect(Number(total?.textContent)).toBe(cells.reduce((sum, value) => sum + value, 0));
    }
  });

  it('shows only the cards and projects of the workspace chosen in the header (AGT-5115)', async () => {
    const stored = localStorage.getItem('studio.workspaceScope');
    try {
      const workspace = (id: string, name: string): RegistryWorkspaceListItem => ({
        id, displayName: id.toUpperCase(), sortOrder: 0, isDefault: false, color: null, createdAt: '',
        projects: [{ id: name.toLowerCase(), displayName: name, workspaceId: id, archived: false } as RegistryWorkspaceListItem['projects'][number]],
      });
      const root = await render(() => {
        TestBed.inject(ProjectLookupService).setWorkspaces([workspace('ws-a', 'Alpha'), workspace('ws-b', 'Beta')]);
        TestBed.inject(WorkspaceScopeService).select('ws-a');
      });

      expect(text(root, 'work-overview-scope')).toBe('WS-A');
      expect(text(root, 'work-overview-meta')).toContain('4 open cards');
      expect(text(root, 'work-tile-escalated-value')).toBe('0');
      expect([...root.querySelectorAll('[data-testid="work-overview-running-row"]')].map(row => row.textContent))
        .toEqual([expect.stringContaining('A-3')]);
      expect([...root.querySelectorAll('[data-testid="work-project-row"]')].map(row => row.getAttribute('data-project')))
        .toEqual(['Alpha']);
    } finally {
      if (stored === null) localStorage.removeItem('studio.workspaceScope');
      else localStorage.setItem('studio.workspaceScope', stored);
    }
  });
});
