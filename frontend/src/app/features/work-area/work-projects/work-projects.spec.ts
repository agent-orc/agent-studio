import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { of, Subject, throwError } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { withStorageValues } from '../../../../testing/browser-storage';
import type { GroupedJobs, RegistryWorkspaceListItem, TaskInfo } from '../../../models/task.model';
import { projectWorkTable, sum } from '../../../models/work-lanes';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { TaskService } from '../../../services/task.service';
import { ReadStatus } from '../../../utils/first-load';
import { WorkspaceScopeService } from '../../../services/workspace-scope.service';
import { WorkProjectsComponent, filterProjectTable } from './work-projects';

function card(projectName: string, state: string, id: string): TaskInfo {
  return { id, taskKey: `${projectName}::${id}`, title: id, state, projectName, enteredLaneAt: '2026-12-14T10:00:00Z',
    lastActivity: '2026-12-14T10:00:00Z' } as TaskInfo;
}

const EMPTY: GroupedJobs = {
  backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [],
  autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [],
};

describe('Projects list filter (AGT-5020, R3)', () => {
  const grouped: GroupedJobs = {
    ...EMPTY,
    backlog: [card('Alpha', '0-backlog', 'a1')],
    ready: [card('Alpha', '2-ready', 'a2'), card('Beta', '2-ready', 'b1')],
    progress: [card('Beta', '3-progress', 'b2')],
    humanReview: [card('Gamma', '5-human-review', 'g1'), card('Beta', '5-human-review', 'b3')],
  };
  const table = projectWorkTable(grouped, ['Alpha', 'Beta', 'Gamma'], Date.parse('2026-12-14T12:00:00Z'));

  it('recomputes the total row from the rows the filter keeps', () => {
    const filtered = filterProjectTable(table, row => row.project !== 'Beta');

    expect(filtered.rows.map(row => row.project)).toEqual(['Alpha', 'Gamma']);
    expect(filtered.totals.open).toBe(3);
    expect(filtered.totals.open).toBe(sum(filtered.rows.map(row => row.summary.total)));
    expect(filtered.totals.groups.map(group => [group.id, group.total])).toEqual([['plan', 2], ['run', 0], ['decide', 1]]);
    for (const lane of filtered.totals.lanes) {
      expect(lane.count).toBe(sum(filtered.rows.map(row => row.summary.lanes.find(entry => entry.state === lane.state)?.count ?? 0)));
    }
  });

  it('keeps the full table when every row passes', () => {
    const all = filterProjectTable(table, () => true);

    expect(all.totals.open).toBe(table.totals.open);
    expect(all.totals.groups).toEqual(table.totals.groups);
  });
});

describe('WorkProjectsComponent', () => {
  afterEach(() => vi.useRealTimers());

  function render(grouped: GroupedJobs, environments = vi.fn(() => of({ environments: [] }))) {
    const board = signal(grouped);
    const tokens = vi.fn(() => of({ hasData: false }));
    const tasks = {
      grouped: board, jobs: () => [], boardRead: new ReadStatus(() => undefined),
      getProjectTokenUsageSummary: tokens, getProjectEnvironments: environments,
    };
    TestBed.configureTestingModule({
      imports: [WorkProjectsComponent],
      providers: [
        provideZonelessChangeDetection(),
        { provide: TaskService, useValue: tasks },
      ],
    });
    const fixture = TestBed.createComponent(WorkProjectsComponent);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    return { fixture, root, board, tokens };
  }

  function workspace(id: string, names: string[]): RegistryWorkspaceListItem {
    return {
      id, displayName: id, sortOrder: 0, isDefault: false, color: null, createdAt: '',
      projects: names.map(displayName => ({
        id: displayName.toLowerCase(), workspaceId: id, displayName, archived: false,
      }) as RegistryWorkspaceListItem['projects'][number]),
    };
  }

  it('cancels the old workspace metrics when the header changes during a read', async () => {
    await withStorageValues(localStorage, { 'studio.workspaceScope': 'ws-a' }, async () => {
      const first = new Subject<{ environments: [] }>();
      const environments = vi.fn().mockReturnValueOnce(first).mockReturnValueOnce(of({ environments: [] }));
      const { fixture, root } = render(EMPTY, environments);
      const workspaces = [workspace('ws-a', ['Alpha']), workspace('ws-b', ['Beta'])];
      TestBed.inject(ProjectLookupService).setWorkspaces(workspaces);
      fixture.componentRef.setInput('workspaces', workspaces);
      fixture.detectChanges();
      expect(root.querySelector('[data-project="Alpha"]')?.textContent).toContain('Loading');
      TestBed.inject(WorkspaceScopeService).select('ws-b');
      fixture.detectChanges();
      first.next({ environments: [] });
      first.complete();
      fixture.detectChanges();
      expect(root.querySelector('[data-project="Alpha"]')).toBeNull();
      expect(root.querySelector('[data-project="Beta"]')?.textContent).toContain('No environments');
      expect(environments.mock.calls).toEqual([['Alpha'], ['Beta']]);
    });
  });

  it('ages completed cards out overnight without a board event or a metrics reload', () => {
    vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'], now: new Date('2026-12-19T09:59:30Z') });
    const { fixture, root, tokens } = render({ ...EMPTY, completed: [card('Alpha', '6-completed', 'a1')] });
    const meta = () => root.querySelector('[data-testid="work-projects-meta"]')?.textContent;
    expect(meta()).toContain('1 completed');
    vi.advanceTimersByTime(8 * 60 * 60_000);
    fixture.detectChanges();
    expect(meta()).toContain('0 completed');
    expect(root.querySelector('tfoot td')?.textContent?.trim()).toBe('0');
    expect(tokens).toHaveBeenCalledTimes(1);
  });

  it('keeps the live board update while one operations read is late and another fails', () => {
    vi.useFakeTimers({ toFake: ['Date'], now: new Date('2026-12-14T09:59:30Z') });
    const pending = new Subject<{ environments: [] }>();
    const environments = vi.fn().mockReturnValueOnce(pending).mockReturnValueOnce(throwError(() => new Error('offline')));
    const { fixture, root, board, tokens } = render({ ...EMPTY, ready: [card('Alpha', '2-ready', 'a1'), card('Beta', '2-ready', 'b1')] }, environments);
    vi.setSystemTime(new Date('2026-12-14T10:00:01Z'));
    board.update(current => ({ ...current, ready: current.ready.slice(1), completed: [card('Alpha', '6-completed', 'a1')] }));
    fixture.detectChanges();
    expect(root.querySelector('[data-project="Beta"]')?.textContent).toContain('Unavailable');
    pending.next({ environments: [] });
    pending.complete();
    fixture.detectChanges();
    expect(root.querySelector('[data-project="Alpha"]')?.textContent).toContain('No environments');
    expect(root.querySelector('[data-testid="work-project-total-open"]')?.textContent).toBe('1');
    expect(root.querySelector('tfoot td')?.textContent?.trim()).toBe('1');
    expect(tokens).toHaveBeenCalledTimes(2);
  });

  it('renders the empty portfolio and all 120 projects after a registry update', () => {
    const { fixture, root, tokens } = render(EMPTY);
    expect(root.textContent).toContain('No projects yet.');
    const large = workspace('Large', Array.from({ length: 120 }, (_, index) => 'App ' + index));
    TestBed.inject(ProjectLookupService).setWorkspaces([large]);
    fixture.componentRef.setInput('workspaces', [large]);
    fixture.detectChanges();
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="work-projects-meta"]')?.textContent).toContain('120 projects');
    expect(tokens).toHaveBeenCalledTimes(120);
    root.querySelector<HTMLButtonElement>('.portfolio__further button')!.click();
    fixture.detectChanges();
    expect(root.querySelectorAll('[data-testid="work-project-row"]')).toHaveLength(120);
  });
});
