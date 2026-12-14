import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import {
  figureDirection, teamEvaluationPath, teamEvaluationProject, templateFigureSummary,
  type TeamEvaluation, type TeamFigureDefinition,
} from '../team-evaluation.model';
import { TeamEvaluationComponent } from './team-evaluation';

const definitions: TeamFigureDefinition[] = [
  { id: 'q1-effect-p50', code: 'Q1', label: 'Time until a decision takes effect, p50', unit: 'hours', lowerIsBetter: true },
  { id: 'q2-overrides', code: 'Q2', label: 'Overridden by the owner', unit: 'per 100 decisions', lowerIsBetter: true },
  { id: 'q5-cost', code: 'Q5', label: 'Cost per decision', unit: 'USD', lowerIsBetter: true },
  { id: 'q9-department-status', code: 'Q9', label: 'Department status', unit: '0 bad, 1 watch, 2 good', lowerIsBetter: false },
];

function cells(values: [string, number | null][]) {
  return values.map(([figure, value]) => ({ figure, value, basis: 3, previousValue: null, direction: null }));
}

const evaluation: TeamEvaluation = {
  teamId: 'ws:alpha', workspaceId: 'ws', projectId: 'alpha', name: 'Alpha', templateName: 'Delivery', templateVersion: 2,
  definitions,
  versions: [
    { version: 'aaaaaaa1', number: 1, keptAtUtc: null, current: false, decisions: 3,
      figures: cells([['q1-effect-p50', 2], ['q2-overrides', 33.3], ['q5-cost', 0.1], ['q9-department-status', 1]]) },
    { version: 'bbbbbbb2', number: 2, keptAtUtc: null, current: true, decisions: 1,
      figures: cells([['q1-effect-p50', 1], ['q2-overrides', 0], ['q5-cost', 0.1], ['q9-department-status', null]]) },
  ],
  decisionsWithoutTeamVersion: 4,
  sameTemplate: [],
  series: [{ figure: 'q2-overrides', team: 'ws:alpha', version: 'aaaaaaa1', week: '2026-11-09', value: 33.3, basis: 3 }],
  assessments: [{
    team: 'ws:alpha', month: '2026-11', status: 'bad', statusReason: 'Per 100 decisions the owner overrode 25',
    figures: [{ figure: 'decisions', label: 'Team decisions', unit: 'decisions', value: 4, previousValue: 0, direction: 'up' }],
    recommendation: 'Save version 2 as template.', version: 'bbbbbbb2', versionNumber: 2, authorInstanceId: 'prs_org',
    writtenAtUtc: '2026-12-01T06:00:00Z',
  }],
  ledgerAvailable: true,
  computedAtUtc: '2026-12-01T06:00:00Z',
};

describe('team evaluation model', () => {
  it('reads routes, paths, directions and template summaries', () => {
    expect(teamEvaluationProject('evaluation')).toBeNull();
    expect(teamEvaluationProject('evaluation:alpha')).toBe('alpha');
    expect(teamEvaluationProject('editor:alpha')).toBeUndefined();
    expect(teamEvaluationPath('ws', 'alpha')).toBe('/api/projects/alpha/team/evaluation');
    expect(teamEvaluationPath('ws', null)).toBe('/api/workspaces/ws/team/evaluation');
    expect(figureDirection(definitions[1], 10, 20)).toBe('better');
    expect(figureDirection(definitions[3], 1, 2)).toBe('worse');
    expect(figureDirection(definitions[2], 0.1, 0.1)).toBe('same');
    expect(figureDirection(definitions[2], null, 0.1)).toBeNull();
    const summary = templateFigureSummary([{ figure: 'q2-overrides', value: 12.5, basis: 8 }, { figure: 'q5-cost', value: 0.25, basis: 8 }]);
    expect(summary.decisions).toBe(8);
    expect(summary.items.map(item => item.text)).toEqual(['12.5 per 100 decisions', '$0.25']);
    expect(templateFigureSummary(undefined)).toEqual({ decisions: 0, items: [] });
  });
});

describe('TeamEvaluationComponent', () => {
  it('compares the current version with the previous one and shows the assessment', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(TeamEvaluationComponent);
    const http = TestBed.inject(HttpTestingController);
    fixture.componentRef.setInput('scope', { workspaceId: 'ws', projectId: 'alpha' });
    fixture.componentRef.setInput('scopeLabel', 'Alpha');
    fixture.detectChanges();
    http.expectOne('/api/projects/alpha/team/evaluation').flush(evaluation);
    fixture.detectChanges();

    const host = fixture.nativeElement as HTMLElement;
    expect(host.querySelector('[data-testid="unattributed-decisions"]')?.textContent).toBe('4');
    expect(host.querySelector('[data-testid="version-tally"]')?.textContent).toContain('Version 2 is better in 2 and worse in');
    const rows = Array.from(host.querySelectorAll('[data-testid="version-comparison"] tbody tr'),
      row => Array.from(row.children, cell => cell.textContent!.replace(/\s+/g, ' ').trim()).join(' | '));
    expect(rows[0]).toBe('Decisions | 3 | 1 | ');
    expect(rows[1]).toContain('Q1');
    expect(rows[1]).toContain('Better');
    expect(rows[3]).toContain('Same');
    expect(rows[4]).toContain('Watch');
    expect(host.querySelector('.assessment [data-tone="danger"]')?.textContent).toContain('Bad');
    expect(host.textContent).toContain('Save version 2 as template.');
    http.verify();
  });

  it('shows the section "Changes this month" of the assessment', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(TeamEvaluationComponent);
    const http = TestBed.inject(HttpTestingController);
    fixture.componentRef.setInput('scope', { workspaceId: 'ws', projectId: 'alpha' });
    fixture.componentRef.setInput('scopeLabel', 'Alpha');
    fixture.detectChanges();
    http.expectOne('/api/projects/alpha/team/evaluation').flush({
      ...evaluation,
      assessments: [{
        ...evaluation.assessments[0],
        changes: {
          total: 3,
          kinds: [{ id: 'team-member', label: 'team member settings', count: 2 }, { id: 'prompt', label: 'prompt', count: 1 }],
          outcomes: [{ id: 'worse', label: 'Worse', count: 1 }, { id: 'measuring', label: 'Measuring', count: 2 }],
          openReverts: [{ decisionId: 'DEC-ALPHA-9', question: 'Revert: Change team member settings prs_a',
            changeDecisionId: 'DEC-INST-4', addresseeKind: 'owner', addressee: 'human:owner' }],
          notes: { available: true, written: 5, members: 2, kinds: [{ id: 'lesson', label: 'lesson', count: 5 }],
            summary: '2 of 3 team members wrote 5 notes, most of kind lesson.' },
        },
      }],
    });
    fixture.detectChanges();

    const section = (fixture.nativeElement as HTMLElement).querySelector('[data-testid="month-changes"]')!;
    const text = section.textContent!.replace(/\s+/g, ' ');
    expect(text).toContain('Changes this month');
    expect(Array.from(section.querySelectorAll('.assessment-figures li'), row => row.textContent!.replace(/\s+/g, ''))).toEqual(
      ['Teammembersettings2', 'Prompt1']);
    expect(text).toContain('Outcomes: Worse 1, Measuring 2');
    expect(section.querySelector('a')?.getAttribute('href')).toBe('#/decisions/DEC-ALPHA-9');
    expect(text).toContain('waits for the owner');
    expect(text).toContain('2 of 3 team members wrote 5 notes');
    http.verify();
  });
});
