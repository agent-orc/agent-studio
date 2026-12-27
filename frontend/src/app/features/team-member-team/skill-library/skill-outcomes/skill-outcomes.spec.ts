import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import type { RegistryProjectSummary } from '../../../../models/task.model';
import { ProjectLookupService } from '../../../../services/project-lookup.service';
import { SkillOutcomesComponent } from './skill-outcomes';
import { totalOf, type SkillOutcomeFigures, type SkillOutcomesResponse } from './skill-outcomes.model';

const base = '/api/workspaces/ws-1/skills/studio/angular';

function figures(overrides: Partial<SkillOutcomeFigures> = {}): SkillOutcomeFigures {
  return { cardsReached: 1, cardsOpen: 0, terminalCards: 1, acceptedTerminalCards: 1, meanFixRounds: 0, cardsWithFindings: 0, ...overrides };
}

const outcomes: SkillOutcomesResponse = {
  interpretation: 'observed-co-occurrence',
  from: null,
  to: null,
  versions: [
    {
      version: '1.0.0',
      projects: [
        { projectId: 'proj-a', figures: figures({ cardsReached: 5, cardsOpen: 1, terminalCards: 4, acceptedTerminalCards: 3, meanFixRounds: 1.5, cardsWithFindings: 2 }) },
        { projectId: 'proj-b', figures: figures({ cardsReached: 3, cardsOpen: 1, terminalCards: 2, acceptedTerminalCards: 1, meanFixRounds: 0, cardsWithFindings: null }) },
      ],
      total: figures(),
    },
    { version: null, projects: [{ projectId: 'proj-a', figures: figures({ cardsOpen: null, terminalCards: null, acceptedTerminalCards: null, meanFixRounds: null }) }], total: figures() },
  ],
};

function project(id: string, displayName: string): RegistryProjectSummary {
  return { id, displayName, shortCode: id, workspaceId: 'ws-1', color: null, cliDefault: null, modelDefault: null, sortOrder: 0,
    storageLocation: '/data/' + id, repositoryPath: null, rootPath: null, repositoryUrl: null, sourceType: 'local-folder', urls: [],
    archived: false, createdAt: '2026-01-01T00:00:00Z' } as RegistryProjectSummary; // fixed-date: registry fixture, not a clock read
}

function setup(): { fixture: ComponentFixture<SkillOutcomesComponent>; http: HttpTestingController; element: HTMLElement } {
  TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  TestBed.inject(ProjectLookupService).setWorkspaces([{ id: 'ws-1', displayName: 'Workspace one', sortOrder: 0, isDefault: true,
    color: null, createdAt: '2026-01-01T00:00:00Z', // fixed-date: registry fixture, not a clock read
    projects: [project('proj-a', 'Alpha'), project('proj-b', 'Beta')] }]);
  const fixture = TestBed.createComponent(SkillOutcomesComponent);
  fixture.componentRef.setInput('workspaceId', 'ws-1');
  fixture.componentRef.setInput('skillId', 'studio/angular');
  fixture.detectChanges();
  return { fixture, http: TestBed.inject(HttpTestingController), element: fixture.nativeElement as HTMLElement };
}

const query = (url: string) => new URL(url, 'http://studio.test').searchParams;

function deliveries(http: HttpTestingController, projectId: string) {
  return http.expectOne(request => request.url.startsWith(`${base}/deliveries?`) && query(request.url).get('projectId') === projectId);
}

function cells(element: HTMLElement, version: string, testId: string): Record<string, string> {
  const row = element.querySelector(`[data-testid="skill-outcomes-version-${version}"] [data-testid="${testId}"]`);
  return Object.fromEntries([...(row?.querySelectorAll<HTMLElement>('[data-figure]') ?? [])]
    .map(cell => [cell.dataset['figure'] ?? '', cell.textContent?.trim() ?? '']));
}

describe('SkillOutcomesComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('reads the delivery count per known version and project, and totals the visible rows', () => {
    const { fixture, http, element } = setup();
    http.expectOne(base + '/outcomes').flush(outcomes);
    const alpha = deliveries(http, 'proj-a');
    expect(query(alpha.request.url).get('version')).toBe('1.0.0');
    expect(query(alpha.request.url).get('pageSize')).toBe('1');
    expect(query(alpha.request.url).has('from')).toBe(false);
    alpha.flush({ delivered: 7 });
    deliveries(http, 'proj-b').flush({ delivered: 4 });
    fixture.detectChanges();

    expect(cells(element, 'v1.0.0', 'skill-outcome-row-proj-a')).toMatchObject({ delivered: '7', cardsReached: '5', meanFixRounds: '1.5' });
    expect(cells(element, 'v1.0.0', 'skill-outcome-total')).toEqual({
      delivered: '11', cardsReached: '8', cardsOpen: '2', terminalCards: '6', acceptedTerminalCards: '4',
      // (1.5 * 4 + 0 * 2) / 6
      meanFixRounds: '1', cardsWithFindings: 'Unknown',
    });
    // A delivery without a recorded version cannot be counted by version, so its deliveries stay unknown.
    expect(cells(element, 'Unknown version', 'skill-outcome-row-proj-a')).toMatchObject({ delivered: 'Unknown', terminalCards: 'Unknown' });
    expect(element.querySelector('[data-testid="skill-outcomes-note"]')?.textContent).toContain('do not measure its effect');
  });

  it('narrows to one project and recomputes each total from its rows', () => {
    const { fixture, http, element } = setup();
    http.expectOne(base + '/outcomes').flush(outcomes);
    deliveries(http, 'proj-a').flush({ delivered: 7 });
    deliveries(http, 'proj-b').flush({ delivered: 4 });
    fixture.detectChanges();

    const select = element.querySelector<HTMLSelectElement>('[data-testid="skill-outcomes-project-filter"]')!;
    expect([...select.options].map(option => option.text)).toEqual(['All projects', 'Alpha', 'Beta']);
    select.value = 'proj-b';
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();

    expect(element.querySelector('[data-testid="skill-outcome-row-proj-a"]')).toBeNull();
    expect(element.querySelector('[data-testid="skill-outcomes-version-Unknown version"]')).toBeNull();
    expect(cells(element, 'v1.0.0', 'skill-outcome-total')).toEqual({
      delivered: '4', cardsReached: '3', cardsOpen: '1', terminalCards: '2', acceptedTerminalCards: '1',
      meanFixRounds: '0', cardsWithFindings: 'Unknown',
    });
  });

  it('keeps a failed delivery count unknown and shows a failed outcomes read with a reload', () => {
    const { fixture, http, element } = setup();
    http.expectOne(base + '/outcomes').flush({ ...outcomes, versions: [outcomes.versions[0]] });
    deliveries(http, 'proj-a').flush({ message: 'down' }, { status: 503, statusText: 'Unavailable' });
    deliveries(http, 'proj-b').flush({ delivered: 4 });
    fixture.detectChanges();
    expect(cells(element, 'v1.0.0', 'skill-outcome-row-proj-a')['delivered']).toBe('Unknown');
    expect(cells(element, 'v1.0.0', 'skill-outcome-total')['delivered']).toBe('Unknown');

    fixture.componentRef.setInput('skillId', 'studio/design');
    fixture.detectChanges();
    http.expectOne('/api/workspaces/ws-1/skills/studio/design/outcomes').flush({ message: 'down' }, { status: 503, statusText: 'Unavailable' });
    fixture.detectChanges();
    expect(element.querySelector('[role="alert"]')?.textContent).toContain('down');
    element.querySelector<HTMLButtonElement>('[role="alert"] button')!.click();
    fixture.detectChanges();
    http.expectOne('/api/workspaces/ws-1/skills/studio/design/outcomes').flush({ ...outcomes, versions: [] });
    fixture.detectChanges();
    expect(element.querySelector('[data-testid="skill-outcomes-empty"]')).not.toBeNull();
  });
});

describe('totalOf', () => {
  const row = (overrides: Partial<SkillOutcomeFigures & { delivered: number | null }> = {}) => ({ delivered: 1, ...figures(overrides) });

  it('sums counts and weights the fix-round mean by terminal cards', () => {
    const total = totalOf([row({ terminalCards: 3, meanFixRounds: 2 }), row({ terminalCards: 1, meanFixRounds: 0 })]);
    expect(total).toMatchObject({ delivered: 2, cardsReached: 2, terminalCards: 4, meanFixRounds: 1.5 });
  });

  it('is unknown for a figure any row leaves unknown, and for a mean without terminal cards', () => {
    expect(totalOf([row(), row({ cardsOpen: null, delivered: null })])).toMatchObject({ cardsOpen: null, delivered: null, cardsReached: 2 });
    expect(totalOf([row({ terminalCards: 0, meanFixRounds: null })]).meanFixRounds).toBeNull();
    expect(totalOf([row(), row({ meanFixRounds: null })]).meanFixRounds).toBeNull();
  });
});
