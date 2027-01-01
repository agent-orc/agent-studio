import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import type { RegistryProjectSummary, RegistryWorkspaceListItem } from '../../../models/task.model';
import type { TeamMemberFigure, TeamMemberReport } from '../team-member-team-view/team-member-team.model';
import { DepartmentsViewComponent, type DepartmentRow } from './departments-view';

const date = '2026-12-10T09:00:00Z';
const figures: TeamMemberFigure[] = [
  { name: 'Checks', value: 24, unit: 'checks', source: 'gate:checks', trend: { direction: 'up', previousValue: 20, previousAt: date } },
  { name: 'Failures', value: 2, unit: 'runs', source: 'gate:failures', trend: { direction: 'down', previousValue: 3, previousAt: date } },
  { name: 'Coverage', value: 87, unit: '%', source: 'gate:coverage', trend: { direction: 'flat', previousValue: 87, previousAt: date } },
];
const report: TeamMemberReport = {
  id: 'report', teamMemberId: 'quality-lead', instanceId: 'prs_quality', template: 'department-v1',
  publishedAtUtc: date, state: 'published', reason: 'completed', status: 'good', statusReason: 'Checks passed.',
  figures, openItems: [], sourcesRead: [], sourcesMissing: [], tokensUsed: 500,
};

function workspace(id: string, projectId: string, displayName: string): RegistryWorkspaceListItem {
  return {
    id, displayName: id, color: null, sortOrder: 0, isDefault: true, createdAt: date,
    projects: [{ id: projectId, displayName } as RegistryProjectSummary],
  };
}

describe('DepartmentsViewComponent', () => {
  it('groups departments across workspaces with statuses, weekly trends, wakes and the latest stub', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(DepartmentsViewComponent);
    const http = TestBed.inject(HttpTestingController);
    fixture.componentRef.setInput('workspaces', [workspace('one', 'alpha', 'Alpha'), workspace('two', 'beta', 'Beta')]);
    fixture.detectChanges();

    const quality: DepartmentRow = {
      projectId: 'alpha', instanceId: 'prs_quality', name: 'Quality', report, stubReason: null, lastRunAtUtc: date,
      nextWake: { atUtc: date, cause: 'self-set' },
    };
    http.expectOne('/api/workspaces/one/team-members/departments').flush([quality]);
    http.expectOne('/api/workspaces/two/team-members/departments').flush([
      { ...quality, projectId: 'beta', instanceId: 'prs_cost', name: 'Cost', report: { ...report, status: 'watch' } },
      { ...quality, projectId: 'beta', instanceId: 'prs_security', name: 'Security', report: { ...report, status: 'bad' } },
      { ...quality, projectId: 'beta', instanceId: 'prs_design', name: 'Design', report: null,
        stubReason: 'workspace-quota-warning', nextWake: null, lastRunAtUtc: null },
    ]);
    fixture.detectChanges();

    const host = fixture.nativeElement as HTMLElement;
    const alpha = host.querySelector('section[aria-labelledby="department-project-alpha"]')!;
    const beta = host.querySelector('section[aria-labelledby="department-project-beta"]')!;
    expect(alpha.querySelector('h2')?.textContent).toBe('Alpha');
    expect(beta.querySelector('h2')?.textContent).toBe('Beta');
    expect(alpha.querySelector('[data-tone="success"]')?.textContent).toContain('good');
    expect(beta.querySelector('[data-tone="warning"]')?.textContent).toContain('watch');
    expect(beta.querySelector('[data-tone="danger"]')?.textContent).toContain('bad');
    expect(Array.from(alpha.querySelectorAll('.trend'), node => node.textContent?.trim())).toEqual(['↑', '↓', '→']);
    expect(alpha.textContent).toContain('Self-set');
    expect(beta.textContent).toContain('No report yet');
    expect(beta.textContent).toContain('Workspace quota warning');

    alpha.querySelector('button')!.click();
    fixture.detectChanges();
    expect(alpha.textContent).toContain('Checks passed.');
    const series = http.match(request => request.url === '/api/workspaces/one/team-members/instances/prs_quality/series');
    expect(series.map(request => request.request.params.get('figure'))).toEqual(['Checks', 'Failures', 'Coverage']);
    for (const request of series) {
      const from = Date.parse(request.request.params.get('from')!);
      const to = Date.parse(request.request.params.get('to')!);
      expect((to - from) / 86_400_000).toBe(90);
      request.flush({ points: [{ at: date, data: figures[0] }], truncated: false });
    }
    fixture.detectChanges();
    expect(alpha.querySelectorAll('svg[role="img"]')).toHaveLength(3);
    http.verify();
  });
});
