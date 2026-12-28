import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
import type { GroupedJobs, RegistryWorkspaceListItem, TaskInfo } from '../../../models/task.model';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { TaskService } from '../../../services/task.service';
import { WorkspaceScopeService } from '../../../services/workspace-scope.service';
import { WorkWorkspacesComponent } from './work-workspaces';

const SCOPE_KEY = 'studio.workspaceScope';
const DAY_MS = 86_400_000;

function card(projectName: string, state: string, id: string, extra: Partial<TaskInfo> = {}): TaskInfo {
  const enteredLaneAt = new Date(Date.now() - 60_000).toISOString();
  return { id, key: id, taskKey: `${projectName}::${id}`, title: id, state, projectName, enteredLaneAt, lastActivity: enteredLaneAt, ...extra } as TaskInfo;
}

function decision(projectName: string, id: string, status: string): TaskInfo {
  return card(projectName, '1-preparation', id, { kind: 'decision', decision: { status, question: 'Which?', options: [] } } as unknown as Partial<TaskInfo>);
}

const daysAgo = (days: number) => ({ enteredLaneAt: new Date(Date.now() - days * DAY_MS).toISOString() });

const GROUPED: GroupedJobs = {
  backlog: [card('Alpha', '0-backlog', 'A-1')],
  preparation: [decision('Alpha', 'A-2', 'pending'), decision('Alpha', 'A-3', 'decided'), decision('Old', 'O-1', 'pending')],
  orchestratorPrep: [], ready: [card('Alpha', '2-ready', 'A-4')],
  progress: [card('Alpha', '3-progress', 'A-5'), card('Second', '3-progress', 'S-1'), card('Second', '3-progress', 'S-2'), card('Second', '3-progress', 'S-4'),
    card('Beta', '3-progress', 'B-1'), card('Old', '3-progress', 'O-2')],
  failedPickup: [], codeNotComplete: [card('Alpha', '3b-code-not-complete', 'A-6')], autoReview: [card('Alpha', '4-auto-review', 'A-7')],
  humanReview: [card('Alpha', '5-human-review', 'A-8'), card('Second', '5-human-review', 'S-3'), card('Old', '5-human-review', 'O-3')],
  escalated: [card('Alpha', '5e-escalated', 'A-9'), card('Old', '5e-escalated', 'O-4')], review: [],
  // Six days is inside this page's window and outside the five days of the Projects page.
  completed: [card('Alpha', '6-completed', 'A-10', daysAgo(6)), card('Alpha', '6-completed', 'A-11', daysAgo(8)), card('Old', '6-completed', 'O-5')],
  archive: [],
};

function workspace(id: string, displayName: string, projects: readonly [name: string, archived?: boolean][]): RegistryWorkspaceListItem {
  return {
    id, displayName, sortOrder: 0, isDefault: false, color: null, createdAt: '',
    projects: projects.map(([name, archived = false]) => ({
      id: `p-${name.toLowerCase()}`, displayName: name, shortCode: name.slice(0, 3).toUpperCase(), workspaceId: id, archived,
    }) as RegistryWorkspaceListItem['projects'][number]),
  };
}

const WORKSPACES = [
  workspace('ws-a', 'Agent Orchestrator', [['Alpha'], ['Second'], ['Old', true]]),
  workspace('ws-b', 'MemoWikis', [['Beta']]),
  workspace('ws-c', 'Privat', [['P1'], ['P2'], ['P3'], ['P4'], ['P5'], ['P6']]),
  workspace('ws-d', 'Schule im Aufbruch', []),
];

describe('WorkWorkspacesComponent (AGT-5561)', () => {
  let fixture: ComponentFixture<WorkWorkspacesComponent>;
  let root: HTMLElement;
  let stored: string | null;

  beforeEach(() => {
    stored = localStorage.getItem(SCOPE_KEY);
    localStorage.removeItem(SCOPE_KEY);
  });

  afterEach(() => {
    if (stored === null) localStorage.removeItem(SCOPE_KEY);
    else localStorage.setItem(SCOPE_KEY, stored);
  });

  async function settle(): Promise<void> {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  }

  async function render(board: 'pending' | 'loaded' = 'loaded'): Promise<void> {
    TestBed.configureTestingModule({
      imports: [WorkWorkspacesComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const tasks = TestBed.inject(TaskService);
    if (board === 'loaded') {
      tasks.grouped.set(GROUPED);
      tasks.boardRead.succeed();
    }
    TestBed.inject(ProjectLookupService).setWorkspaces(WORKSPACES);
    fixture = TestBed.createComponent(WorkWorkspacesComponent);
    root = fixture.nativeElement;
    await settle();
  }

  /** Answers goal reads until none is left: the page reads one workspace after the other. */
  async function answerGoals(items: Record<string, object[]>, failing: readonly string[] = []): Promise<string[]> {
    const read: string[] = [];
    const http = TestBed.inject(HttpTestingController);
    for (let requests = goalRequests(http); requests.length; requests = goalRequests(http)) {
      for (const request of requests) {
        const project = request.request.url.split('/')[3];
        read.push(project);
        if (failing.includes(project)) request.flush('no', { status: 500, statusText: 'Failed' });
        else request.flush({ items: items[project] ?? [] });
      }
      await settle();
    }
    return read;
  }

  function goalRequests(http: HttpTestingController) {
    return http.match(request => request.url.endsWith('/goals')).filter(request => !request.cancelled);
  }

  const tile = (id: string) => root.querySelector<HTMLElement>(`[data-workspace="${id}"]`)!;
  const part = (id: string, testid: string) => tile(id).querySelector<HTMLElement>(`[data-testid="${testid}"]`)!;
  /** The text parts one space apart: the layout separates them without whitespace. */
  function text(element: Node | null): string {
    const parts = element?.nodeType === Node.TEXT_NODE ? [element.textContent ?? ''] : [...element?.childNodes ?? []].map(text);
    return parts.map(entry => entry.replace(/\s+/g, ' ').trim()).filter(Boolean).join(' ');
  }
  const projectNames = (id: string) => [...tile(id).querySelectorAll('[data-testid="work-workspace-project"]')]
    .map(row => row.getAttribute('data-project'));

  it('lists every workspace in registry order and marks the chosen one, whatever the header scope', async () => {
    await render();
    TestBed.inject(WorkspaceScopeService).select('ws-b');
    await settle();

    expect([...root.querySelectorAll('[data-testid="work-workspace-open"]')].map(text))
      .toEqual(['Agent Orchestrator', 'MemoWikis', 'Privat', 'Schule im Aufbruch']);
    expect([...root.querySelectorAll('[data-workspace]')].filter(entry => text(entry).includes('Current'))
      .map(entry => entry.getAttribute('data-workspace'))).toEqual(['ws-b']);
    expect(text(part('ws-a', 'work-workspace-running'))).toBe('5');
  });

  it('counts the cards of a workspace and sums the tiles above them', async () => {
    await render();

    const figures = (id: string) => ['running', 'review', 'decisions', 'escalated', 'completed']
      .map(name => text(part(id, `work-workspace-${name}`)));
    expect(figures('ws-a')).toEqual(['5', '2', '1', '1', '1']);
    expect(figures('ws-b')).toEqual(['1', '0', '0', '0', '0']);
    expect(text(root.querySelector('[data-testid="work-workspaces-sum"]')))
      .toBe('All workspaces 6 running 2 in review 1 open decision 1 escalated');
  });

  it('neither lists nor counts archived projects', async () => {
    await render();
    const read = await answerGoals({});

    expect(text(part('ws-a', 'work-workspace-project-count'))).toBe('2 active projects');
    expect(root.textContent).not.toContain('Old');
    expect(text(part('ws-a', 'work-workspace-escalated'))).toBe('1');
    expect(read).not.toContain('p-old');
  });

  it('puts the project with the most running cards first and opens the rest after five', async () => {
    await render();

    expect(projectNames('ws-a')).toEqual(['Second', 'Alpha']);
    expect(text(tile('ws-a').querySelector('[data-project="Alpha"]'))).toBe('ALP Alpha 2 running');
    expect(projectNames('ws-c')).toHaveLength(5);
    const more = part('ws-c', 'work-workspace-show-all');
    expect(text(more)).toContain('Show all');
    more.click();
    await settle();
    expect(projectNames('ws-c')).toHaveLength(6);
    expect(more.getAttribute('aria-expanded')).toBe('true');
    expect(text(tile('ws-d'))).toContain('No active projects.');
  });

  it('chooses the workspace and opens the Overview, its decisions or a project', async () => {
    await render();
    const tabs = TestBed.inject(StudioTabStateService);
    const scope = TestBed.inject(WorkspaceScopeService);

    part('ws-b', 'work-workspace-open').click();
    expect(scope.workspaceId()).toBe('ws-b');
    expect(tabs.activeTab()).toEqual({ kind: 'welcome' });

    part('ws-a', 'work-workspace-decisions').click();
    expect(scope.workspaceId()).toBe('ws-a');
    // `#/decisions/needs` parses to this view.
    expect(tabs.activeTab()).toEqual({ kind: 'decision-desk', view: 'needs' });

    tile('ws-a').querySelector<HTMLElement>('[data-project="Second"]')!.click();
    expect(tabs.activeTab()).toMatchObject({ kind: 'hub', projectName: 'Second', section: 'overview' });
  });

  it('counts open goals and those with a problem', async () => {
    await render();
    expect(part('ws-a', 'work-workspace-goals-pending')).not.toBeNull();
    await answerGoals({
      'p-alpha': [{ state: 'active', problemCount: 2 }, { state: 'closed', problemCount: 1 }, { state: 'draft', problemCount: 0 }],
      'p-second': [{ state: 'healthy', problemCount: 0 }],
    });

    expect(text(part('ws-a', 'work-workspace-goals'))).toBe('Goals 2 open 1 with a problem');
    expect(text(part('ws-b', 'work-workspace-goals'))).toBe('Goals 0 open');
  });

  it('keeps the card numbers when a goals read fails, and reads the goals again on request', async () => {
    await render();
    await answerGoals({ 'p-beta': [{ state: 'active', problemCount: 0 }] }, ['p-alpha']);

    expect(text(part('ws-a', 'work-workspace-goals'))).toContain('Goals not available');
    expect(text(part('ws-a', 'work-workspace-running'))).toBe('5');
    expect(text(part('ws-b', 'work-workspace-goals'))).toBe('Goals 1 open none with a problem');

    part('ws-a', 'work-workspace-goals-retry').click();
    await settle();
    await answerGoals({ 'p-alpha': [{ state: 'active', problemCount: 0 }] });
    expect(text(part('ws-a', 'work-workspace-goals'))).toBe('Goals 1 open none with a problem');
  });

  it('shows placeholders instead of zeros before the board answered', async () => {
    await render('pending');

    expect(part('ws-a', 'first-load-skeleton')).not.toBeNull();
    expect(part('ws-a', 'work-workspace-running')).toBeNull();
    expect(text(tile('ws-a').querySelector('[data-project="Alpha"]'))).toBe('ALP Alpha');
    expect(root.querySelector('[data-testid="work-workspaces-sum"] [data-testid="first-load-skeleton"]')).not.toBeNull();
  });
});
