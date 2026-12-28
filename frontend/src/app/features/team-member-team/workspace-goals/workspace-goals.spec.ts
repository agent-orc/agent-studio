import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { RegistryProjectSummary, RegistryWorkspaceListItem } from '../../../models/task.model';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { WorkspaceScopeService } from '../../../services/workspace-scope.service';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
import type { GoalList, GoalView } from '../goals-view/goals.model';
import { WorkspaceGoalsComponent } from './workspace-goals';

function goal(key: string, type: GoalView['type'], state: GoalView['state'], title = key): GoalView {
  return {
    key, type, title, state, owner: 'steering', responsible: { name: 'Morgan', filled: true }, contributors: [], measure: null, targetDate: null, health: null, heldAs: null, check: null,
    threshold: null, consequence: null, reviewDate: null, rank: type === 'guardrail' ? 1 : null, hardLimit: false, continuesOutcome: null,
    history: [], lastStateChange: null, documents: [], path: `goals/${key}.md`, revision: '1',
  };
}

function list(projectName: string, items: GoalView[]): GoalList {
  return { projectName, folder: 'goals', count: items.length, items, invalid: [] };
}

function project(id: string, displayName: string): RegistryProjectSummary {
  return { id, displayName, workspaceId: 'ws', archived: false } as RegistryProjectSummary;
}

const WORKSPACE: RegistryWorkspaceListItem = {
  id: 'ws', displayName: 'Product', sortOrder: 0, isDefault: true, color: null, createdAt: '',
  projects: [project('PROJ-1', 'Alpha'), project('PROJ-2', 'Beta'), project('PROJ-3', 'Gamma')],
};

describe('WorkspaceGoalsComponent (AGT-5116)', () => {
  async function mount(ended: GoalView[] = []) {
    TestBed.configureTestingModule({
      imports: [WorkspaceGoalsComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    TestBed.inject(ProjectLookupService).setWorkspaces([WORKSPACE]);
    TestBed.inject(WorkspaceScopeService).select('ws');
    const fixture = TestBed.createComponent(WorkspaceGoalsComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/PROJ-1/goals').flush(list('Alpha', [goal('ALP-G2', 'outcome', 'active', 'Ship faster'), goal('ALP-G1', 'guardrail', 'healthy'), ...ended]));
    http.expectOne('/api/projects/PROJ-2/goals').flush(list('Beta', [goal('BET-G1', 'outcome', 'proposed')]));
    http.expectOne('/api/projects/PROJ-3/goals').flush('down', { status: 500, statusText: 'Error' });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    return { fixture, root };
  }

  const keys = (root: HTMLElement) => Array.from(root.querySelectorAll('[data-testid="workspace-goal-row"] [data-key]')).map(entry => entry.getAttribute('data-key'));
  const projects = (root: HTMLElement) => Array.from(root.querySelectorAll('[data-testid="workspace-goal-project"]')).map(entry => entry.textContent!.trim());

  it('keeps the inspected goal when its member changes and the table is sorted again', async () => {
    const { fixture, root } = await mount();
    const inspected = () => root.querySelector('[data-testid="workspace-goal-inspector"]')!.textContent;
    const unfilled = { ...goal('ALP-G3', 'guardrail', 'healthy', 'Costs stay low'), rank: 2, responsible: { filled: false } };
    fixture.componentInstance.selectedId.set(null);
    fixture.componentInstance.replaceGoal('PROJ-1', { ...unfilled, key: 'ALP-G1' });
    await fixture.whenStable();
    expect(inspected()).toContain('Costs stay low');
    fixture.componentInstance.selectedId.set(null);
    // ALP-G1 is the first guardrail of Alpha; another goal of the project moves before it.
    fixture.componentInstance.replaceGoal('PROJ-1', { ...unfilled, key: 'ALP-G2', rank: 1, title: 'Moves to the front' });
    await fixture.whenStable();
    expect(keys(root)[0]).toBe('ALP-G2');
    expect(inspected()).toContain('Costs stay low');
  });

  it('lists the goals of every project in one table, guardrails first within a project', async () => {
    const { root } = await mount();
    expect(keys(root)).toEqual(['ALP-G1', 'ALP-G2', 'BET-G1']);
    expect(projects(root)).toEqual(['Alpha', 'Alpha', 'Beta']);
    expect(root.querySelector('[data-testid="workspace-goals-meta"]')!.textContent).toContain('3 goals in 2 of 3 projects in Product');
    expect(root.querySelector('[data-testid="workspace-goals-failed"]')!.textContent).toContain('Gamma');
  });

  it('narrows the table with the Project filter and shows the chosen goal in the inspector', async () => {
    const { fixture, root } = await mount();
    const select = root.querySelector<HTMLSelectElement>('[data-testid="workspace-goals-project-filter"]')!;
    expect(Array.from(select.options).map(option => option.textContent!.trim())).toEqual(['All projects', 'Alpha', 'Beta', 'Gamma']);
    select.value = 'PROJ-2';
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(keys(root)).toEqual(['BET-G1']);
    expect(root.querySelector('[data-testid="workspace-goal-inspector"]')!.textContent).toContain('Beta');

    select.value = 'PROJ-3';
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="workspace-goals-empty"]')!.textContent).toContain('No goals in the projects that could be read.');
  });

  it('says that there are no goals only after every project answered, and offers a retry when none did (AGT-5403)', async () => {
    TestBed.configureTestingModule({
      imports: [WorkspaceGoalsComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    TestBed.inject(ProjectLookupService).setWorkspaces([WORKSPACE]);
    TestBed.inject(WorkspaceScopeService).select('ws');
    const fixture = TestBed.createComponent(WorkspaceGoalsComponent);
    const root = fixture.nativeElement as HTMLElement;
    const http = TestBed.inject(HttpTestingController);
    const answer = async (reply: (id: string) => void) => {
      ['PROJ-1', 'PROJ-2', 'PROJ-3'].forEach(reply);
      await fixture.whenStable();
      fixture.detectChanges();
    };
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="first-load-skeleton"]')).not.toBeNull();
    expect(root.textContent).not.toMatch(/\b0\b|no goals|No project/);

    await answer(id => http.expectOne(`/api/projects/${id}/goals`).flush('down', { status: 500, statusText: 'Error' }));
    expect(root.textContent).toContain('Not available');
    expect(root.textContent).not.toMatch(/\b0\b|no goals|No project/);

    root.querySelector<HTMLButtonElement>('[data-testid="first-load-retry"]')!.click();
    fixture.detectChanges();
    await answer(id => http.expectOne(`/api/projects/${id}/goals`).flush(list(id, [])));
    expect(root.querySelector('[data-testid="workspace-goals-empty"]')!.textContent).toContain('No project in this workspace has goals yet.');
    expect(root.querySelector('[data-testid="workspace-goals-meta"]')!.textContent).toContain('0 goals');
  });

  it('lists ended Outcomes in Archive, newest first (AGT-5558)', async () => {
    const { fixture, root } = await mount([
      { ...goal('ALP-G3', 'outcome', 'achieved'), archivedAt: '2026-12-01T09:00:00Z' },
      { ...goal('ALP-G4', 'outcome', 'dropped'), archivedAt: '2026-12-09T09:00:00Z' },
      { ...goal('ALP-G5', 'outcome', 'closed'), archivedAt: '2026-12-05T09:00:00Z' },
    ]);
    expect(keys(root)).toEqual(['ALP-G1', 'ALP-G2', 'BET-G1']);
    root.querySelector<HTMLButtonElement>('#workspace-goals-panel-tab-archive')!.click();
    fixture.detectChanges();
    expect(keys(root)).toEqual(['ALP-G4', 'ALP-G5', 'ALP-G3']);
    const text = root.querySelector('[data-testid="workspace-goals-table"]')!.textContent!;
    for (const part of ['Result', 'Responsible', 'Date', 'Dropped', 'Closed', 'Achieved', '9 Dec 2026']) expect(text).toContain(part);
    expect(root.querySelector('[data-testid="workspace-goal-inspector"]')!.textContent).toContain('ALP-G4');
  });

  it('opens the chosen goal on its project Goals page', async () => {
    const { fixture, root } = await mount();
    root.querySelectorAll<HTMLButtonElement>('[data-testid="workspace-goal-row"] button')[1].click();
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="workspace-goal-inspector"]')!.textContent).toContain('Ship faster');
    root.querySelector<HTMLButtonElement>('[data-testid="workspace-goal-open"]')!.click();
    expect(TestBed.inject(StudioTabStateService).activeTab()).toEqual({ kind: 'team', teamMemberId: 'goals:PROJ-1', goalKey: 'ALP-G2', workspaceId: 'ws' });
  });
});
