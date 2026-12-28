import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import type { RegistryProjectSummary, RegistryWorkspaceListItem } from '../../../../models/task.model';
import { ProjectLookupService } from '../../../../services/project-lookup.service';
import { WorkspaceScopeService } from '../../../../services/workspace-scope.service';
import type { ProjectCycleTimeResponse, TaskCycleTimeRow } from '../../models/project-cycle-time.model';
import { WorkspaceJourneysComponent, mergeJourneys } from './workspace-journeys.component';

const STAGES = { preparation: 0, queueWait: 300, coding: 1800, reviewWait: 0, testGate: 300, reviewOther: 0, integration: 0, humanReview: 600, unattributed: 0 };

function row(key: string, model: string | null, lead: number): TaskCycleTimeRow {
  return {
    taskId: key.toLowerCase(), taskKey: key, title: key, terminalState: '6-completed', watchPath: '', createdAt: '2026-12-10T00:00:00Z',
    firstClaimedAt: null, completedAt: '2026-12-11T00:00:00Z', completionSource: 'ledger', stages: STAGES, reviewRunSeconds: 0,
    leadTimeSeconds: lead, cycleTimeSeconds: null, codingRuns: 1, reviewRounds: 0, bounceRounds: 0, integrationAttempts: 0,
    integrationOutcome: null, integrationStage: null, dataGaps: [], backwardTransitions: 0, transitions: [], model,
  };
}

function response(project: string, tasks: TaskCycleTimeRow[]): ProjectCycleTimeResponse {
  return {
    project, projectId: null, shortCode: null, window: '7d', capturedAt: '2026-12-15T00:00:00Z', since: null,
    coverage: { tasksInWindow: tasks.length } as ProjectCycleTimeResponse['coverage'],
    aggregates: [{ stage: 'coding', label: 'Coding run', kind: 'stage', unit: 'seconds', highlighted: false, count: 1, p50: 1, p90: 1, max: 1, mean: 1, total: 1 }],
    integrationOutcomes: [], transitions: {} as ProjectCycleTimeResponse['transitions'], tasks,
  } as ProjectCycleTimeResponse;
}

function project(id: string, displayName: string): RegistryProjectSummary {
  return { id, displayName, workspaceId: 'ws', archived: false } as RegistryProjectSummary;
}

const WORKSPACE: RegistryWorkspaceListItem = {
  id: 'ws', displayName: 'Product', sortOrder: 0, isDefault: true, color: null, createdAt: '',
  projects: [project('PROJ-1', 'Alpha'), project('PROJ-2', 'Beta')],
};

describe('mergeJourneys (AGT-5116)', () => {
  it('puts every project into one cohort and names the project of each row', () => {
    const merged = mergeJourneys([
      { project: 'Alpha', value: response('Alpha', [row('A-1', 'opus', 60)]) },
      { project: 'Broken', value: null },
      { project: 'Beta', value: response('Beta', [row('B-1', null, 120), row('B-2', 'sonnet', 180)]) },
    ])!;
    expect(merged.project).toBe('All projects');
    expect(merged.tasks.map(task => [task.taskKey, task.projectName])).toEqual([['A-1', 'Alpha'], ['B-1', 'Beta'], ['B-2', 'Beta']]);
    expect(merged.aggregates[0].label).toBe('Coding run');
    expect(mergeJourneys([{ project: 'Broken', value: null }])).toBeNull();
  });
});

describe('WorkspaceJourneysComponent (AGT-5116)', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  async function mount() {
    TestBed.configureTestingModule({
      imports: [WorkspaceJourneysComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    TestBed.inject(ProjectLookupService).setWorkspaces([WORKSPACE]);
    TestBed.inject(WorkspaceScopeService).select('ws');
    const fixture = TestBed.createComponent(WorkspaceJourneysComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/diagnostics/page-speed').flush({ setUp: true, deploy: null, measuredAtUtc: null, notice: null, pages: [] });
    const root = fixture.nativeElement as HTMLElement;
    const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    return { fixture, http, root, settle };
  }

  const count = (root: HTMLElement) => root.querySelector('[data-testid="journey-kpis"] .studio-metric__value')!.textContent!.trim();
  const choose = (root: HTMLElement, testid: string, value: string) => {
    const select = root.querySelector<HTMLSelectElement>(`[data-testid="${testid}"]`)!;
    select.value = value;
    select.dispatchEvent(new Event('change'));
  };

  it('reads the journeys of every project in the header workspace and filters them by project and model', async () => {
    const { http, root, settle } = await mount();
    const alpha = http.expectOne(request => request.url === '/api/projects/Alpha/cycle-time');
    expect(alpha.request.params.get('detail')).toBe('transitions');
    alpha.flush(response('Alpha', [row('A-1', 'opus', 60), row('A-2', 'sonnet', 90)]));
    http.expectOne(request => request.url === '/api/projects/Beta/cycle-time').flush(response('Beta', [row('B-1', 'opus', 120)]));
    await settle();

    expect(root.querySelector('[data-testid="workspace-journeys-meta"]')!.textContent).toContain('2 projects in Product');
    expect(count(root)).toBe('3');
    expect(Array.from(root.querySelectorAll('[data-testid="workspace-journeys-project"]')).map(entry => entry.textContent)).toEqual([
      expect.stringContaining('Alpha'), expect.stringContaining('Beta'),
    ]);

    choose(root, 'journey-project-filter', 'Alpha');
    await settle();
    expect(count(root)).toBe('2');
    choose(root, 'journey-model-filter', 'opus');
    await settle();
    expect(count(root)).toBe('1');
    choose(root, 'journey-project-filter', '');
    await settle();
    expect(count(root)).toBe('2');
  });

  it('names a project whose journeys could not be read and shows the others', async () => {
    const { http, root, settle } = await mount();
    http.expectOne(request => request.url === '/api/projects/Alpha/cycle-time').flush('down', { status: 500, statusText: 'Error' });
    http.expectOne(request => request.url === '/api/projects/Beta/cycle-time').flush(response('Beta', [row('B-1', 'opus', 120)]));
    await settle();
    expect(root.querySelector('[data-testid="workspace-journeys-failed"]')!.textContent).toContain('Alpha');
    expect(count(root)).toBe('1');
  });
});
